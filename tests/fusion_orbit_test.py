"""Checks for the Fusion pivot rules and orbit math. Runs without Fusion:

    python -I tests/fusion_orbit_test.py
"""
import importlib.util
import math
import os
import sys
import types

_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'navigation', 'fusion', 'SpaceKatFusion', 'orbit.py')
_spec = importlib.util.spec_from_file_location('spacekat_orbit', _PATH)
orbit = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(orbit)

_count = 0


def require(passed, description):
    global _count
    _count += 1
    if not passed:
        raise AssertionError('Fusion 旋转中心自测失败（第 %d 项）：%s' % (_count, description))


def near(a, b, tolerance=1e-9):
    return all(abs(x - y) <= tolerance for x, y in zip(a, b))


def camera_frame(eye, target, up):
    back = orbit.unit(orbit.sub(eye, target))
    right = orbit.unit(orbit.cross(up, back))
    return right, orbit.unit(orbit.cross(back, right)), back


def screen(point, eye, target, up):
    """Pivot position in camera coordinates: unchanged means it stays put on screen."""
    right, true_up, back = camera_frame(eye, target, up)
    offset = orbit.sub(point, eye)
    return orbit.dot(offset, right), orbit.dot(offset, true_up), orbit.dot(offset, back)


def orbit_keeps_pivot_on_screen():
    eye, target, up = (0.0, -50.0, 10.0), (0.0, 0.0, 0.0), (0.0, 0.0, 1.0)
    pivot = (8.0, 3.0, -2.0)  # a surface point off the camera target
    before = screen(pivot, eye, target, up)
    for axis in ((1, 0, 0), (0, 0, 1), orbit.unit((1, 2, 3))):
        e, t, u = eye, target, up
        for _ in range(90):
            e, t, u = orbit.orbit(e, t, u, axis, math.radians(4), pivot)
        require(near(screen(pivot, e, t, u), before, 1e-7), '绕枢轴旋转时枢轴保持在屏幕原位')
        require(abs(orbit.length(orbit.sub(e, pivot)) - orbit.length(orbit.sub(eye, pivot))) < 1e-9,
                '相机到枢轴的距离不变')
        require(abs(orbit.length(orbit.sub(e, t)) - orbit.length(orbit.sub(eye, target))) < 1e-9,
                '相机到目标点的距离不变，缩放不受影响')


def orbit_about_target_matches_previous_behaviour():
    eye, target, up = (3.0, -40.0, 7.0), (1.0, 2.0, 3.0), (0.0, 0.0, 1.0)
    axis, angle = orbit.unit((0.2, 0.3, 1.0)), 0.37
    e, t, u = orbit.orbit(eye, target, up, axis, angle, target)
    previous_eye = orbit.add(target, orbit.rotate(orbit.sub(eye, target), axis, angle))
    require(near(e, previous_eye) and near(t, target) and near(u, orbit.rotate(up, axis, angle)),
            '枢轴为目标点时与原实现一致')


def pivot_priority():
    target = (0.0, 0.0, 0.0)
    require(orbit.choose_pivot((1, 2, 3), (4, 5, 6), (7, 8, 9), target) == ((1, 2, 3), 'model'),
            '整个模型可见时绕模型中心')
    require(orbit.choose_pivot(None, (4, 5, 6), (7, 8, 9), target) == ((4, 5, 6), 'surface'),
            '放大后绕屏幕中心下的模型表面')
    require(orbit.choose_pivot(None, None, (7, 8, 9), target) == ((7, 8, 9), 'selection'),
            '射线没打到模型时用屏幕上的选中位置')
    require(orbit.choose_pivot(None, None, None, target) == (target, 'target'), '都没有时退回相机目标点')
    require(orbit.choose_pivot(None, (float('nan'), 0, 0), None, target)[1] == 'target', '忽略无效点')


def ray_and_hits():
    origin, direction = orbit.ray_origin((0, -10, 0), (0, 0, 0), True, (-1, -1, -1), (1, 1, 1))
    require(near(origin, (0, -10, 0)) and near(direction, (0, 1, 0)), '透视相机从眼点发射')
    origin, direction = orbit.ray_origin((0, -0.5, 0), (0, 0, 0), False, (-5, -5, -5), (5, 5, 5))
    require(origin[1] < -5 and near(direction, (0, 1, 0)), '正交相机从模型外侧发射，不漏掉眼点后方的几何')
    hits = [(0, 4, 0), (0, -3, 0), (0, 1, 0), (float('inf'), 0, 0)]
    require(orbit.nearest_hit((0, 0, 0), (0, 1, 0), hits) == (0, 1, 0), '取射线前方最近的命中点')
    require(orbit.nearest_hit((0, 0, 0), (0, 1, 0), [(0, -1, 0)]) is None, '忽略射线后方的点')


def visibility():
    require(orbit.inside_view([(0, 0), (800, 600), (400, 300)], 800, 600), '投影点都在视口内')
    require(not orbit.inside_view([(0, 0), (801, 10)], 800, 600), '有点超出视口')
    require(not orbit.inside_view([(10, 10), None], 800, 600), '投影失败视为不可见')
    require(len(orbit.box_corners((0, 0, 0), (1, 2, 3))) == 8, '包围盒 8 个角点')


def gesture_boundaries():
    tracker = orbit.GestureTracker()
    zero = (0,) * 6
    rotate = (0, 0, 0, 1, 0, 0)
    require(tracker.observe(rotate) == (1, True), '开始旋转时更新手势代次')
    require(tracker.observe(rotate) == (1, True), '持续旋转时保持手势代次')
    require(tracker.observe(zero) == (1, False), '记录零输入，即使界面帧被合并')
    require(tracker.observe(rotate) == (2, True), '快速再次旋转时产生新手势')
    require(orbit.GestureTracker().observe(rotate) == (1, True), '新会话重新开始手势跟踪')


def projection_failure_keeps_box():
    class Point:
        def __init__(self, x, y, z):
            self.x, self.y, self.z = x, y, z
        @staticmethod
        def create(x, y, z):
            return Point(x, y, z)
    class Collection:
        count = 0
        @staticmethod
        def create():
            return Collection()
    class Root:
        boundingBox = types.SimpleNamespace(minPoint=Point(-5, -5, -5), maxPoint=Point(5, 5, 5))
        def findBRepUsingRay(self, origin, direction, entity_type, tolerance, visible, hits):
            self.origin = origin
    root = Root()
    core = types.ModuleType('adsk.core')
    core.Point3D = core.Vector3D = Point
    core.ObjectCollection = Collection
    core.CameraTypes = types.SimpleNamespace(OrthographicCameraType=0)
    fusion = types.ModuleType('adsk.fusion')
    fusion.Design = types.SimpleNamespace(cast=lambda product: product)
    fusion.BRepEntityTypes = types.SimpleNamespace(BRepBodyEntityType=0)
    adsk = types.ModuleType('adsk')
    adsk.core, adsk.fusion = core, fusion
    package = types.ModuleType('spacekat_test')
    package.__path__ = []
    saved = {name: sys.modules.get(name) for name in ('adsk', 'adsk.core', 'adsk.fusion', 'spacekat_test', 'spacekat_test.orbit')}
    try:
        sys.modules.update({'adsk': adsk, 'adsk.core': core, 'adsk.fusion': fusion,
                            'spacekat_test': package, 'spacekat_test.orbit': orbit})
        path = os.path.join(os.path.dirname(_PATH), 'camera.py')
        spec = importlib.util.spec_from_file_location('spacekat_test.camera', path)
        camera_module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(camera_module)
        camera = types.SimpleNamespace(eye=Point(0, -.5, 0), target=Point(0, 0, 0), cameraType=0)
        class View:
            width, height = 800, 600
            def modelToViewSpace(self, point):
                raise RuntimeError('projection failed')
        view = View()
        view.camera = camera
        app = types.SimpleNamespace(activeProduct=types.SimpleNamespace(rootComponent=root),
                                    userInterface=types.SimpleNamespace(activeSelections=types.SimpleNamespace(count=0)))
        camera_module.find_pivot(app, view)
        require(root.origin.y < -5, '投影失败后正交射线仍从包围盒外开始')
    finally:
        for name, value in saved.items():
            if value is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = value


if __name__ == '__main__':
    orbit_keeps_pivot_on_screen()
    orbit_about_target_matches_previous_behaviour()
    pivot_priority()
    ray_and_hits()
    visibility()
    gesture_boundaries()
    projection_failure_keeps_box()
    print('PASS: %d Fusion pivot and orbit checks' % _count)
    sys.exit(0)
