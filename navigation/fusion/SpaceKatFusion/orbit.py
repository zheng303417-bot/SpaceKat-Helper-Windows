"""Pure camera math for SpaceKat Fusion navigation.

No Fusion imports, so the rules can be tested outside Fusion. Points and
vectors are (x, y, z) tuples in Fusion model units.
"""
import math


class GestureTracker:
    """Track observed rotation starts, even if intermediate frames coalesce."""
    def __init__(self):
        self.rotating = False
        self.generation = 0

    def observe(self, axes):
        rotating = any(abs(axis) > 0.0001 for axis in axes[3:])
        if rotating and not self.rotating:
            self.generation += 1
        self.rotating = rotating
        return self.generation, rotating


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
