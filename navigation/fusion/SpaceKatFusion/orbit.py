"""Pure camera math for SpaceKat Fusion navigation.

No Fusion imports, so the rules can be tested outside Fusion. Points and
vectors are (x, y, z) tuples in Fusion model units.
"""
import math


class GestureTracker:
    """Track rotation and whole-device gesture starts across coalesced frames."""
    def __init__(self):
        self.rotating = False
        self.generation = 0
        self.moving = False
        self.motion_generation = 0

    def observe(self, axes):
        rotating = any(abs(axis) > 0.0001 for axis in axes[3:])
        moving = any(abs(axis) > 0.0001 for axis in axes)
        if rotating and not self.rotating:
            self.generation += 1
        if moving and not self.moving:
            self.motion_generation += 1
        self.rotating = rotating
        self.moving = moving
        return self.generation, rotating, self.motion_generation, moving


def add(a, b):
    return tuple(x + y for x, y in zip(a, b))


def sub(a, b):
    return tuple(x - y for x, y in zip(a, b))


def scale(a, s):
    return tuple(x * s for x in a)


def dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def cross(a, b):
    return (a[1]*b[2] - a[2]*b[1], a[2]*b[0] - a[0]*b[2], a[0]*b[1] - a[1]*b[0])


def length(a):
    return math.sqrt(dot(a, a))


def unit(a):
    size = length(a)
    if not math.isfinite(size) or size < 1e-12:
        raise ValueError('Invalid direction')
    return scale(a, 1.0 / size)


def finite(point):
    return (point is not None and len(point) == 3 and
            all(isinstance(v, (int, float)) and math.isfinite(v) for v in point))


def rotate(v, axis, angle):
    """Rotate vector v about a unit axis by angle radians (Rodrigues)."""
    c, s = math.cos(angle), math.sin(angle)
    return add(add(scale(v, c), scale(cross(axis, v), s)),
               scale(axis, dot(axis, v) * (1 - c)))


def orbit(eye, target, up, axis, angle, pivot):
    """Rotate the whole camera about a world-space pivot.

    Eye and target move together, so the pivot keeps its place on screen
    while the model turns around it. Returns (eye, target, up).
    """
    eye = add(pivot, rotate(sub(eye, pivot), axis, angle))
    target = add(pivot, rotate(sub(target, pivot), axis, angle))
    return eye, target, rotate(up, axis, angle)


class PivotMemory:
    """Keeps the rotation centre from one push to the next, as 3DxWare does.

    Turning the view moves a different surface under the screen centre, so
    picking again on every push makes the centre jump around. The kept point
    is dropped once pan and zoom since it was chosen add up to TRAVEL_LIMIT
    (view heights for pan, natural-log scale for zoom), and by the caller
    after a view command, a document switch or a camera change made by other
    means, such as the mouse.
    """
    TRAVEL_LIMIT = 0.05

    def __init__(self):
        self.point = None
        self.travel = 0.0

    def forget(self):
        self.point = None
        self.travel = 0.0

    def remember(self, point):
        self.point = tuple(point) if finite(point) else None
        self.travel = 0.0

    def moved(self, axes, dt, zoom_rate=1.8):
        """Add one frame of pan (view heights per second per unit) and zoom."""
        if self.point is None or len(axes) < 3 or not (dt > 0):
            return
        x, y, z = axes[0], axes[1], axes[2]
        self.travel += (abs(x) + abs(y) + zoom_rate * abs(z)) * dt

    def usable(self):
        return self.point is not None and self.travel <= self.TRAVEL_LIMIT


def camera_axes(eye, target, up):
    """Screen right, screen up and toward-viewer unit vectors."""
    back = unit(sub(eye, target))
    right = unit(cross(up, back))
    return right, unit(cross(back, right)), back


def turn(eye, target, up, rates, step, pivot, world_up=None):
    """Turn the camera by rates (rx, ry, rz) about the screen's right, up and
    toward-viewer axes, step radians per unit rate, around pivot.

    With world_up (horizon lock) roll is ignored and the spin turns about the
    world's vertical axis, then the tilt about the new screen-right axis. Both
    steps keep a level horizon level, so there is no slow drift.
    Returns (eye, target, up).
    """
    rx, ry, rz = rates
    right, true_up, back = camera_axes(eye, target, up)
    if world_up is None:
        rotation = add(add(scale(right, rx), scale(true_up, ry)), scale(back, rz))
        amount = length(rotation)
        if amount > 0:
            eye, target, up = orbit(eye, target, true_up, scale(rotation, 1 / amount), amount * step, pivot)
        return eye, target, up
    vertical = unit(world_up)
    # Upside down, spin about the downward axis so the model still turns the way the cap does.
    if dot(vertical, true_up) < 0:
        vertical = scale(vertical, -1)
    up = true_up
    if ry:
        eye, target, up = orbit(eye, target, up, vertical, ry * step, pivot)
    if rx:
        right = camera_axes(eye, target, up)[0]
        eye, target, up = orbit(eye, target, up, right, rx * step, pivot)
    return eye, target, up


def retarget(eye, target, point):
    """Slide the camera target along the line of sight to the depth of point.

    The picture does not change, but zoom then approaches that depth and slows
    down near it, and pan moves things at that depth one view height per unit,
    like 3DxWare. A point behind the eye leaves the target unchanged.
    """
    offset = sub(target, eye)
    forward = unit(offset)
    if not finite(point):
        return target
    depth = dot(sub(point, eye), forward)
    if not math.isfinite(depth) or depth <= 1e-6 * length(offset):
        return target
    return add(eye, scale(forward, depth))


def box_corners(low, high):
    return [(x, y, z) for x in (low[0], high[0]) for y in (low[1], high[1]) for z in (low[2], high[2])]


def inside_view(points_2d, width, height):
    """True when every projected point lies inside the viewport."""
    if not points_2d or width <= 0 or height <= 0:
        return False
    for point in points_2d:
        if point is None:
            return False
        x, y = point
        if not (math.isfinite(x) and math.isfinite(y) and 0 <= x <= width and 0 <= y <= height):
            return False
    return True


def ray_origin(eye, target, perspective, model_low, model_high):
    """Start of the screen-centre ray, in front of everything that can be seen.

    A perspective camera sees nothing behind the eye. An orthographic camera
    can see geometry behind its eye, so the ray starts outside the model box.
    Returns (origin, unit direction).
    """
    direction = unit(sub(target, eye))
    if perspective or model_low is None or model_high is None:
        return eye, direction
    centre = scale(add(model_low, model_high), .5)
    reach = length(sub(model_high, model_low)) + length(sub(eye, centre))
    return sub(eye, scale(direction, reach)), direction


def nearest_hit(origin, direction, points):
    """Closest hit in front of the ray origin, or None."""
    best, best_t = None, None
    for point in points:
        if not finite(point):
            continue
        t = dot(sub(point, origin), direction)
        if t < 0:
            continue
        if best_t is None or t < best_t:
            best, best_t = tuple(point), t
    return best


def choose_pivot(fit_centre, ray_hit, selection, fallback):
    """Auto pivot, in order: model centre while the whole model is visible,
    the model surface at the screen centre, the selected point on screen,
    then the camera target. Returns (point, source)."""
    for point, source in ((fit_centre, 'model'), (ray_hit, 'surface'), (selection, 'selection')):
        if finite(point):
            return tuple(point), source
    return tuple(fallback), 'target'
