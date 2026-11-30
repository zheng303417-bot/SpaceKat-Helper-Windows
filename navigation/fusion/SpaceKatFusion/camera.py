"""Fusion viewport camera navigation. Call apply_view and find_pivot on Fusion's main thread."""
import math

import adsk.core
import adsk.fusion

from .orbit import (add as _add, sub as _sub, scale as _scale, dot as _dot, cross as _cross,
                    unit as _unit, rotate as _rotate, orbit as _orbit, box_corners, inside_view,
                    ray_origin, nearest_hit, choose_pivot)


def _xyz(v):
    return (v.x, v.y, v.z)


def _point(v):
    return adsk.core.Point3D.create(*v)


def _vector(v):
    return adsk.core.Vector3D.create(*v)


def _extents(camera):
    # getExtents/setExtents superseded viewExtents in October 2023.
    if hasattr(camera, 'getExtents'):
        ok, width, height = camera.getExtents()
        if ok and math.isfinite(width) and math.isfinite(height) and width > 0 and height > 0:
            return width, height
        raise ValueError('Invalid orthographic camera extents')
    radius = camera.viewExtents
    if not math.isfinite(radius) or radius <= 0:
        raise ValueError('Invalid orthographic camera extent')
    return 2 * radius, 2 * radius


def _set_extents(camera, width, height):
    if hasattr(camera, 'setExtents'):
        if not camera.setExtents(width, height):
            raise RuntimeError('Fusion rejected camera extents')
    else:
        camera.viewExtents = height / 2


def _on_screen(viewport, point):
    projected = viewport.modelToViewSpace(_point(point))
    if not projected:
        return None
    return projected.x, projected.y


def find_pivot(app, viewport, report=None):
    """Choose the rotation centre once, when a rotation starts.

    Order: model centre while the whole model is visible; otherwise the model
    surface under the screen centre; otherwise the last selected point if it
    is on screen; otherwise the camera target. Returns (point, source).
    Each lookup is optional: a failure falls through to the next rule.
    """
    camera = viewport.camera
    eye, target = _xyz(camera.eye), _xyz(camera.target)
    perspective = camera.cameraType != adsk.core.CameraTypes.OrthographicCameraType
    width, height = viewport.width, viewport.height
    root = low = high = fit_centre = ray_hit = selection = None
    try:
        design = adsk.fusion.Design.cast(app.activeProduct)
        root = design.rootComponent if design else None
        box = root.boundingBox if root else None
        if box:
            low, high = _xyz(box.minPoint), _xyz(box.maxPoint)
    except Exception:
        low = high = None
        if report:
            report('无法读取模型包围盒，改用其他旋转中心规则。')

    if low is not None and high is not None:
        try:
            corners_3d = box_corners(low, high)
            forward = _sub(target, eye)
            in_front = not perspective or all(_dot(_sub(c, eye), forward) > 0 for c in corners_3d)
            if in_front and inside_view([_on_screen(viewport, c) for c in corners_3d], width, height):
                fit_centre = _scale(_add(low, high), .5)
        except Exception:
            if report:
                report('无法投影模型包围盒，改用其他旋转中心规则。')

    if fit_centre is None and root:
        try:
            origin, direction = ray_origin(eye, target, perspective, low, high)
            hits = adsk.core.ObjectCollection.create()
            root.findBRepUsingRay(_point(origin), _vector(direction),
                                  adsk.fusion.BRepEntityTypes.BRepBodyEntityType, -1.0, True, hits)
            ray_hit = nearest_hit(origin, direction, [_xyz(hits.item(i)) for i in range(hits.count)])
        except Exception:
            if report:
                report('屏幕中心射线拾取失败，改用其他旋转中心规则。')

    if fit_centre is None and ray_hit is None:
        try:
            selections = app.userInterface.activeSelections
            for i in reversed(range(selections.count)):
                picked = selections.item(i).point
                if not picked:
                    continue
                point = _xyz(picked)
                in_front = not perspective or _dot(_sub(point, eye), _sub(target, eye)) > 0
                if in_front and inside_view([_on_screen(viewport, point)], width, height):
                    selection = point
                    break
        except Exception:
            if report:
                report('无法读取选中位置，改用相机目标点作为旋转中心。')

    return choose_pivot(fit_centre, ray_hit, selection, target)


def apply_view(viewport, axes, dt, commands, pivot=None):
    """Apply ordered commands and one incremental six-axis step; return changed.

    axes are X, Y, Z, Rx, Ry, Rz, shaped in [-3, 3]. Positive X/Y
    move the model right/up; positive Z zooms in. Commands: 2 fit,
    3 top, 5 right, 6 front. Rotation turns about pivot, a world-space
    point chosen when the rotation started; None uses the camera target.
    """
    changed = False
    orientations = {3: adsk.core.ViewOrientations.TopViewOrientation,
                    5: adsk.core.ViewOrientations.RightViewOrientation,
                    6: adsk.core.ViewOrientations.FrontViewOrientation}
    for command in commands:
        if command == 2 or command in orientations:
            camera = viewport.camera
            camera.isSmoothTransition = False
            if command == 2:
                camera.isFitView = True
            else:
                camera.viewOrientation = orientations[command]
            viewport.camera = camera
            changed = True

    if len(axes) != 6 or not math.isfinite(dt) or dt <= 0:
        return changed
    if any(not math.isfinite(v) or abs(v) > 3 for v in axes):
        return changed
    dt = min(dt, 0.04)
    if not any(axes):
        return changed

    x, y, z, rx, ry, rz = axes
    camera = viewport.camera
    eye, target, up = _xyz(camera.eye), _xyz(camera.target), _xyz(camera.upVector)
    back_offset = _sub(eye, target)
    distance = math.sqrt(_dot(back_offset, back_offset))
    back = _unit(back_offset)
    right = _unit(_cross(up, back))
    up = _unit(_cross(back, right))

    orthographic = camera.cameraType == adsk.core.CameraTypes.OrthographicCameraType
    if orthographic:
        width, height = _extents(camera)
        span = height
    else:
        # Field of view is in radians. Height at the target gives pan scale.
        span = 2 * distance * math.tan(camera.perspectiveAngle / 2)
        if not math.isfinite(span) or span <= 0:
            span = distance

    shift = _add(_scale(right, -x * dt * span), _scale(up, -y * dt * span))
    target = _add(target, shift)
    eye = _add(eye, shift)

    # Axis-angle rotation in camera coordinates preserves a valid up vector
    # through poles, allowing unrestricted pitch and roll. The camera orbits
    # the fixed pivot, so the part under it stays in place on screen.
    rotation = _add(_add(_scale(right, rx), _scale(up, ry)), _scale(back, rz))
    amount = math.sqrt(_dot(rotation, rotation))
    if amount > 0:
        axis = _scale(rotation, 1 / amount)
        centre = pivot if pivot is not None else target
        eye, target, up = _orbit(eye, target, up, axis, amount * dt * 1.8, centre)
    back_offset = _sub(eye, target)

    factor = math.exp(-1.8 * z * dt)
    if orthographic:
        if z:
            _set_extents(camera, max(1e-9, width * factor), max(1e-9, height * factor))
    else:
        back_offset = _scale(back_offset, max(1e-9, distance * factor) / distance)

    eye = _add(target, back_offset)
    camera.eye = _point(eye)
    camera.target = _point(target)
    camera.upVector = _vector(_unit(up))
    camera.isSmoothTransition = False
    camera.isFitView = False
    viewport.camera = camera
    return True
