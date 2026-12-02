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


def turn_matches_free_rotation():
    eye, target, up = (3.0, -40.0, 7.0), (1.0, 2.0, 3.0), (0.0, 0.2, 1.0)
    pivot, rates, step = (2.0, 1.0, 0.0), (0.4, -0.7, 0.3), 0.05
    right, true_up, back = orbit.camera_axes(eye, target, up)
    rotation = orbit.add(orbit.add(orbit.scale(right, rates[0]), orbit.scale(true_up, rates[1])),
                         orbit.scale(back, rates[2]))
    amount = orbit.length(rotation)
    expected = orbit.orbit(eye, target, true_up, orbit.scale(rotation, 1 / amount), amount * step, pivot)
    actual = orbit.turn(eye, target, up, rates, step, pivot)
    require(all(near(a, b) for a, b in zip(actual, expected)), '未锁定地平线时旋转与原实现一致')


def horizon_lock():
    world_up = (0.0, 0.0, 1.0)
    pivot = (8.0, 3.0, -2.0)
    for start_up in ((0.0, 0.0, 1.0), (0.0, 0.0, -1.0)):
        eye, target, up = (0.0, -50.0, 10.0), (0.0, 0.0, 0.0), start_up
        free = (eye, target, up)
        before = screen(pivot, eye, target, up)
        worst = 0.0
        for i in range(400):
            rates = (0.7 if i < 200 else -0.9, 1.1, 0.8)  # roll is ignored while locked
            eye, target, up = orbit.turn(eye, target, up, rates, 0.02, pivot, world_up)
            free = orbit.turn(free[0], free[1], free[2], rates, 0.02, pivot)
            right = orbit.camera_axes(eye, target, up)[0]
            worst = max(worst, abs(orbit.dot(right, world_up)))
        require(worst < 1e-9, '锁定地平线：同时前翻、左右转和侧滚，屏幕横轴始终水平')
        require(near(screen(pivot, eye, target, up), before, 1e-7), '锁定地平线时旋转中心仍留在屏幕原位')
        free_right = orbit.camera_axes(*free)[0]
        require(abs(orbit.dot(free_right, world_up)) > 1e-3, '未锁定时同样操作会歪（对照）')

    # Spin direction on screen does not depend on which way the world axis points.
    eye, target, up = (0.0, -50.0, 0.0), (0.0, 0.0, 0.0), (0.0, 0.0, 1.0)
    a = orbit.turn(eye, target, up, (0, 1, 0), 0.1, target, (0.0, 0.0, 1.0))
    b = orbit.turn(eye, target, up, (0, 1, 0), 0.1, target, (0.0, 0.0, -1.0))
    require(near(a[0], b[0]), '竖直轴取正取反时左右转方向一致')


def retarget_keeps_view():
    eye, target = (0.0, -50.0, 10.0), (0.0, 0.0, 0.0)
    surface = (3.0, -20.0, 4.0)
    moved = orbit.retarget(eye, target, surface)
    old_dir, new_dir = orbit.unit(orbit.sub(target, eye)), orbit.unit(orbit.sub(moved, eye))
    require(near(old_dir, new_dir), '目标点沿视线移动，画面不变')
    depth = orbit.dot(orbit.sub(surface, eye), old_dir)
    require(abs(orbit.length(orbit.sub(moved, eye)) - depth) < 1e-9, '目标点移到所看表面的深度，缩放在表面附近减速')
    require(orbit.retarget(eye, target, (0.0, -80.0, 10.0)) == target, '眼点后方的点不改目标')
    require(orbit.retarget(eye, target, None) == target, '没有焦点时不改目标')


def pivot_memory():
    memory = orbit.PivotMemory()
    require(not memory.usable(), '一开始没有保留的旋转中心')
    memory.remember((1.0, 2.0, 3.0))
    for _ in range(500):
        memory.moved((0.0, 0.0, 0.0, 1.5, -2.0, 0.0), 0.016)
    require(memory.usable() and memory.point == (1.0, 2.0, 3.0), '只旋转时一直保留同一个旋转中心')
    memory.moved((0.5, 0.0, 0.0), 0.05)
    require(memory.usable(), '平移不到 5% 屏高时仍保留')
    memory.moved((0.5, 0.0, 0.0), 0.06)
    require(not memory.usable(), '平移超过 5% 屏高后重新选点')
    memory.remember((4.0, 5.0, 6.0))
    memory.moved((0.0, 0.0, 1.0), 0.03)
    require(not memory.usable() and memory.point == (4.0, 5.0, 6.0), '缩放超过约 5% 后重新选点')
    memory.remember((float('nan'), 0.0, 0.0))
    require(memory.point is None, '不保留无效点')
    memory.remember((1.0, 1.0, 1.0))
    memory.forget()
    require(not memory.usable(), '视图命令或切换文档后清空')


def visibility():
    require(orbit.inside_view([(0, 0), (800, 600), (400, 300)], 800, 600), '投影点都在视口内')
    require(not orbit.inside_view([(0, 0), (801, 10)], 800, 600), '有点超出视口')
    require(not orbit.inside_view([(10, 10), None], 800, 600), '投影失败视为不可见')
    require(len(orbit.box_corners((0, 0, 0), (1, 2, 3))) == 8, '包围盒 8 个角点')


def gesture_boundaries():
    tracker = orbit.GestureTracker()
    zero = (0,) * 6
    rotate = (0, 0, 0, 1, 0, 0)
    require(tracker.observe(rotate) == (1, True, 1, True), '开始旋转时更新手势代次')
    require(tracker.observe(rotate) == (1, True, 1, True), '持续旋转时保持手势代次')
    require(tracker.observe(zero) == (1, False, 1, False), '记录零输入，即使界面帧被合并')
    require(tracker.observe(rotate) == (2, True, 2, True), '快速再次旋转时产生新手势')
    require(orbit.GestureTracker().observe(rotate) == (1, True, 1, True), '新会话重新开始手势跟踪')
    tracker = orbit.GestureTracker()
    pan, zoom = (1, 0, 0, 0, 0, 0), (0, 0, 1, 0, 0, 0)
    require(tracker.observe(pan) == (0, False, 1, True), '纯平移也开始整体手势')
    require(tracker.observe(zoom) == (0, False, 1, True), '连续平移与缩放属于同一手势')
    tracker.observe(zero)
    require(tracker.observe(zoom) == (0, False, 2, True), '快速松开后缩放产生新手势')
    require(tracker.observe(rotate) == (1, True, 2, True), '连续转向旋转只改变旋转代次')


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


def dispatcher_gesture_boundaries():
    core = types.ModuleType('adsk.core')
    core.CustomEventHandler = core.DocumentEventHandler = type('Handler', (), {})
    core.CameraTypes = types.SimpleNamespace(OrthographicCameraType=0)
    adsk = types.ModuleType('adsk')
    adsk.core = core
    package = types.ModuleType('spacekat_dispatch_test')
    package.__path__ = []
    camera = types.ModuleType('spacekat_dispatch_test.camera')
    calls = []
    camera.find_pivot = lambda *args: (calls.append('pick') or ((1, 2, 3), 'model'))
    camera.world_up = lambda app: (0, 0, 1)
    camera.view_moved = lambda view: False
    camera.on_screen = lambda view, point: True
    camera.apply_view = lambda *args: False
    modules = {'adsk': adsk, 'adsk.core': core, 'spacekat_dispatch_test': package,
               'spacekat_dispatch_test.orbit': orbit, 'spacekat_dispatch_test.camera': camera}
    saved = {name: sys.modules.get(name) for name in modules}
    try:
        sys.modules.update(modules)
        path = os.path.join(os.path.dirname(_PATH), 'SpaceKatFusion.py')
        spec = importlib.util.spec_from_file_location('spacekat_dispatch_test.dispatch', path)
        dispatch = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(dispatch)
        viewport = types.SimpleNamespace(camera=types.SimpleNamespace(cameraType=1), refresh=lambda: None)
        dispatch._app = types.SimpleNamespace(activeViewport=viewport)
        dispatch._foreground = lambda: True
        dispatch._now = lambda: 100
        dispatch._report = lambda message: None
        pan, zoom, rotate = (1, 0, 0, 0, 0, 0), (0, 0, 1, 0, 0, 0), (0, 0, 0, 1, 0, 0)
        current = [pan]
        dispatch._latest_input = lambda now: (None, True, 100, current[0], 0, 0, 0)
        handler = dispatch._InputHandler()

        def deliver(rotation, rotating, motion, moving=True):
            dispatch._frame = ([], 0, rotation, rotating, motion, moving)
            handler.notify(None)

        deliver(0, False, 1)
        require(len(calls) == 0, '纯平移不拾取焦点')
        current[0] = zoom
        viewport.camera.cameraType = 0
        deliver(0, False, 1)
        require(len(calls) == 0, '正交缩放不拾取焦点')
        viewport.camera.cameraType = 1
        deliver(0, False, 1)
        require(len(calls) == 1, '连续手势中加入透视缩放时拾取焦点')
        dispatch._memory.moved(zoom, 0.06)
        deliver(0, False, 2)
        require(len(calls) == 2, '快速松开后再次缩放且超过阈值时重新选焦点')
        current[0] = rotate
        deliver(1, True, 3)
        deliver(2, True, 4)
        require(len(calls) == 2 and dispatch._pivot == (1, 2, 3), '仅旋转的快速松手继续复用旋转中心')
        require(dispatch._vertical == (0, 0, 1), '不依赖缩放拾取即可获取旋转竖直轴')

        dispatch._memory.forget()
        def slow_pick(*args):
            # The reader observes release and a new push while Fusion is picking.
            dispatch._frame = ([], 0, 2, False, 6, True)
            return (9, 9, 9), 'model'
        dispatch.find_pivot = slow_pick
        current[0] = zoom
        deliver(2, False, 5)
        require(dispatch._memory.point is None and dispatch._focus is None,
                '缓慢拾取期间松开并再次推动时丢弃旧结果')
        dispatch._memory.remember((1, 2, 3))
        dispatch._foreground = lambda: False
        deliver(2, False, 6)
        require(dispatch._memory.point is None, '失去前台焦点后清除旋转中心')
        dispatch._foreground = lambda: True
        dispatch._memory.remember((1, 2, 3))
        dispatch._epoch = 1
        dispatch._frame = ([], 1, 0, False, 1, True)
        dispatch.find_pivot = camera.find_pivot
        handler.notify(None)
        require(dispatch._memory.point == (1, 2, 3) and len(calls) == 3,
                '发布端重连后重新拾取，不使用之前的旋转中心')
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
    dispatcher_gesture_boundaries()
    turn_matches_free_rotation()
    horizon_lock()
    retarget_keeps_view()
    pivot_memory()
    print('PASS: %d Fusion pivot and orbit checks' % _count)
    sys.exit(0)
