"""Fusion main-thread dispatcher for the local SpaceKat bridge."""
import ctypes
from ctypes import wintypes
import math
import os
import struct
import threading
import time
import traceback

import adsk.core
from .camera import apply_view, find_pivot, world_up, view_moved, on_screen
from .orbit import GestureTracker, PivotMemory

_MAP_NAME = r'Local\SpaceKat.FusionCamera.Input.v1'
_READY_NAME = r'Local\SpaceKat.FusionCamera.Ready.v1'
_EVENT_ID = 'SpaceKat.FusionCamera.Input.v1'
_MAP_SIZE = 832
_LEGACY_MAP_SIZE = 824  # helpers before the flags field
_FLAGS_OFFSET = 824
_LOCK_HORIZON = 1
_MAGIC = 0x32464B53
_CAPACITY = 32
_MAX_AGE_MS = 150
_COMMANDS = (2, 3, 5, 6)

_kernel = ctypes.WinDLL('kernel32', use_last_error=True)
_user = ctypes.WinDLL('user32', use_last_error=True)
_kernel.OpenFileMappingW.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR)
_kernel.OpenFileMappingW.restype = wintypes.HANDLE
_kernel.MapViewOfFile.argtypes = (wintypes.HANDLE, wintypes.DWORD, wintypes.DWORD, wintypes.DWORD, ctypes.c_size_t)
_kernel.MapViewOfFile.restype = ctypes.c_void_p
_kernel.UnmapViewOfFile.argtypes = (ctypes.c_void_p,)
_kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
_kernel.CreateEventW.argtypes = (ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR)
_kernel.CreateEventW.restype = wintypes.HANDLE
_kernel.SetEvent.argtypes = (wintypes.HANDLE,)
_kernel.ResetEvent.argtypes = (wintypes.HANDLE,)
_kernel.GetTickCount64.restype = ctypes.c_ulonglong
_user.GetForegroundWindow.restype = wintypes.HWND
_user.GetAncestor.argtypes = (wintypes.HWND, wintypes.UINT)
_user.GetAncestor.restype = wintypes.HWND
_user.GetWindow.argtypes = (wintypes.HWND, wintypes.UINT)
_user.GetWindow.restype = wintypes.HWND
_user.GetWindowThreadProcessId.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.DWORD))

_app = None
_handler = None
_document_handler = None
_event = None
_worker = None
_stop = None
_ready = None
_lock = threading.Lock()
_pending = False
_frame = None
_epoch = 0
_last_render = None
_pivot = None  # world-space rotation centre, fixed for one rotation gesture
_consumed_epoch = None
_consumed_gesture = None
_consumed_motion = None
_gesture = False  # the focus has been chosen for the current push
_focus = None  # focus point waiting for the first frame that moves the camera
_vertical = None  # world vertical axis, read once per push
_memory = PivotMemory()  # rotation centre kept across pushes until the view is panned, zoomed or moved
_errors_reported = set()


def _now():
    return int(_kernel.GetTickCount64())


def _foreground():
    hwnd = _user.GetForegroundWindow()
    if not hwnd or _user.GetAncestor(hwnd, 2) != hwnd or _user.GetWindow(hwnd, 4):
        return False
    pid = wintypes.DWORD()
    _user.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value == os.getpid()


def _distance(new, old):
    return (new - old) & 0xffffffff


def _report(message):
    if message not in _errors_reported:
        _errors_reported.add(message)
        try:
            adsk.core.Application.log('SpaceKat Fusion: ' + message,
                                      adsk.core.LogLevels.InfoLogLevel, adsk.core.LogTypes.FileLogType)
        except Exception:
            pass


def _read_i32(address):
    return ctypes.c_int32.from_address(address).value


class _Mapping:
    def __init__(self):
        self.handle = _kernel.OpenFileMappingW(4, False, _MAP_NAME)
        self.address = None
        self.size = _MAP_SIZE
        if self.handle:
            self.address = _kernel.MapViewOfFile(self.handle, 4, 0, 0, _MAP_SIZE)
            if not self.address:
                # An older helper has no flags field.
                self.size = _LEGACY_MAP_SIZE
                self.address = _kernel.MapViewOfFile(self.handle, 4, 0, 0, _LEGACY_MAP_SIZE)
            if not self.address:
                self.close()

    def close(self):
        if self.address:
            _kernel.UnmapViewOfFile(self.address)
            self.address = None
        if self.handle:
            _kernel.CloseHandle(self.handle)
            self.handle = None

    def snapshot(self, now):
        address = self.address
        before = _read_i32(address)
        if before & 1:
            return None
        data = ctypes.string_at(address, self.size)
        if before != _read_i32(address):
            return None
        magic, expires, sample = struct.unpack_from('<Iqq', data, 4)
        axes = struct.unpack_from('<6f', data, 24)
        head, floor = struct.unpack_from('<ii', data, 48)
        flags = struct.unpack_from('<i', data, _FLAGS_OFFSET)[0] if self.size >= _FLAGS_OFFSET + 4 else 0
        active = magic == _MAGIC and now < expires <= now + 1000
        motion_fresh = (0 < sample <= now and now - sample < _MAX_AGE_MS and
                        all(math.isfinite(axis) and abs(axis) <= 3.01 for axis in axes))
        if not motion_fresh:
            sample = 0
            axes = (0.0,) * 6
        return data, active, sample, axes, head, floor, flags

    def button(self, data, sequence):
        offset = 56 + ((sequence - 1) & 31) * 24
        expected = ctypes.c_int32(sequence).value
        first, command, pid = struct.unpack_from('<iiI', data, offset)
        tick = struct.unpack_from('<q', data, offset + 16)[0]
        if first != expected or _read_i32(self.address + offset) != expected:
            return None
        return command, pid, tick


def _latest_input(now):
    mapping = _Mapping()
    try:
        return mapping.snapshot(now) if mapping.address else None
    finally:
        mapping.close()


def _invalidate():
    global _frame, _epoch
    with _lock:
        _frame = None
        _epoch += 1


def _queue(commands, epoch, gesture, rotating, motion, moving):
    global _frame, _pending
    with _lock:
        previous = _frame
        if previous is not None and previous[1] == epoch:
            commands = (previous[0] + commands)[-_CAPACITY:]
        _frame = commands, epoch, gesture, rotating, motion, moving
        if _pending:
            return
        _pending = True
    try:
        if not _app.fireCustomEvent(_EVENT_ID):
            with _lock:
                _pending = False
    except Exception:
        with _lock:
            _pending = False


def _run_reader():
    cursor = None
    enabled = False
    tracker = GestureTracker()
    try:
        while not _stop.wait(0.016):
            # Do not keep the mapping alive after its publisher has exited.
            mapping = _Mapping()
            if not mapping.address:
                mapping.close()
                cursor = None
                if enabled:
                    _invalidate()
                    enabled = False
                _stop.wait(0.2)
                continue
            try:
                now = _now()
                snapshot = mapping.snapshot(now)
                if snapshot is None:
                    continue
                data, active, _, axes, head, floor, _ = snapshot
                active = active and _foreground()
                if not active:
                    cursor = head
                    if enabled:
                        _invalidate()
                        enabled = False
                    continue
                # A backwards head means the publisher restarted; discard its history.
                if cursor is not None and _distance(head, cursor) >= 0x80000000:
                    enabled = False
                    cursor = None
                if not enabled:
                    cursor = head
                    enabled = True
                    _invalidate()
                    tracker = GestureTracker()
                was_moving = tracker.moving
                gesture, rotating, motion, moving = tracker.observe(axes)
                if 0 < _distance(floor, cursor) < 0x80000000:
                    cursor = floor
                available = _distance(head, cursor)
                if available > _CAPACITY:
                    cursor = ctypes.c_int32(head - _CAPACITY).value
                    available = _CAPACITY
                commands = []
                for unused in range(available):
                    cursor = ctypes.c_int32(cursor + 1).value
                    button = mapping.button(data, cursor)
                    if button:
                        command, pid, tick = button
                        if (command in _COMMANDS and pid == os.getpid() and
                                0 < tick <= now and now - tick < _MAX_AGE_MS):
                            commands.append((command, tick, cursor))
                with _lock:
                    already_pending = _pending
                if commands or already_pending or moving or was_moving:
                    with _lock:
                        epoch = _epoch
                    _queue(commands, epoch, gesture, rotating, motion, moving)
            finally:
                mapping.close()
    except Exception:
        # Do not call Fusion APIs from a worker thread.
        _invalidate()
        if _ready:
            _kernel.ResetEvent(_ready)

class _InputHandler(adsk.core.CustomEventHandler):
    def notify(self, args):
        global _pending, _frame, _last_render, _pivot, _consumed_epoch, _consumed_gesture, _consumed_motion
        global _gesture, _focus, _vertical
        with _lock:
            _pending = False
            frame = _frame
            _frame = None
            epoch = _epoch
        now = _now()
        foreground = _foreground()
        if not frame or frame[1] != epoch or not foreground:
            if not foreground or (frame and frame[1] != epoch):
                _memory.forget()
            _end_gesture()
            return
        if _consumed_epoch != epoch:
            _end_gesture()
            _memory.forget()
            _consumed_epoch, _consumed_gesture, _consumed_motion = epoch, None, None
        # Recheck the producer after the event waited in Fusion's queue.
        latest = _latest_input(now)
        if not latest or not latest[1]:
            _end_gesture()
            _memory.forget()
            return
        _, _, _, axes, head, floor, flags = latest
        commands = [command for command, tick, sequence in frame[0]
                    if 0 < tick <= now and now - tick < _MAX_AGE_MS
                    and 0 < _distance(sequence, floor) < 0x80000000
                    and _distance(head, sequence) < _CAPACITY]
        moving = any(abs(axis) > 0.0001 for axis in axes)
        rotating = any(abs(axis) > 0.0001 for axis in axes[3:])
        if frame[4] != _consumed_motion:
            _end_gesture()
            _consumed_motion = frame[4]
        if frame[2] != _consumed_gesture:
            _pivot = None
            _consumed_gesture = frame[2]
        # Wait for the reader to observe this state so an unobserved restart
        # cannot accidentally reuse the previous gesture's pivot.
        if ((moving and not frame[5]) or (rotating and not frame[3])) and not commands:
            _end_gesture()
            return
        # Frames stop arriving after release, so a gap also ends the gesture.
        paused = _last_render is None or time.monotonic() - _last_render > 0.25
        if commands:
            _memory.forget()
        if commands or paused:
            # A new push chooses a new focus depth.
            _gesture = False
            _focus = None
            _vertical = None
        if commands or not rotating or paused:
            # The active centre is restored from _memory when turning resumes.
            _pivot = None
        if not commands and not moving:
            _last_render = None
            return
        try:
            viewport = _app.activeViewport
            if not viewport:
                _end_gesture()
                return
            if moving and not commands and _vertical is None:
                _vertical = world_up(_app)
            perspective = viewport.camera.cameraType != adsk.core.CameraTypes.OrthographicCameraType
            need_focus = abs(axes[2]) > 0.0001 and perspective and not commands and not _gesture
            need_pivot = rotating and _pivot is None and not commands
            if (need_focus or need_pivot) and _memory.point is not None:
                if view_moved(viewport):
                    _memory.forget()
                    _report('视图被鼠标或其他操作改变过，重新选旋转中心。')
                elif _memory.usable() and on_screen(viewport, _memory.point):
                    # Keep the previous centre while the user has only been turning the view.
                    if need_focus:
                        _focus = _memory.point
                        _gesture = True
                        need_focus = False
                    if need_pivot:
                        _pivot = _memory.point
                        need_pivot = False
            if need_focus or need_pivot:
                # One lookup serves both: its depth steers zoom and pan for this
                # push, and it is the rotation centre when the push turns the view.
                point, source = find_pivot(_app, viewport, _report)
                # Picking can be slow on a detailed model. Check for a
                # release, a new gesture or loss of focus before using it.
                latest = _latest_input(_now())
                with _lock:
                    still_current = epoch == _epoch and (_frame is None or
                        (_frame[2] == frame[2] and _frame[4] == frame[4] and _frame[5]))
                if (not still_current or not latest or not latest[1] or not _foreground()
                        or not any(abs(axis) > 0.0001 for axis in latest[3])
                        or (need_focus and abs(latest[3][2]) <= 0.0001)
                        or (need_pivot and not any(abs(axis) > 0.0001 for axis in latest[3][3:]))):
                    _end_gesture()
                    if epoch != _epoch or not latest or not latest[1] or not _foreground():
                        _memory.forget()
                    return
                axes, flags = latest[3], latest[6]
                _memory.remember(point)
                if need_focus:
                    _focus = point
                    _gesture = True
                if need_pivot:
                    _pivot = point
                    _report('旋转中心来源：' + {'model': '模型中心', 'surface': '屏幕中心下的模型表面',
                                             'selection': '选中位置', 'target': '相机目标点'}[source])
            vertical = _vertical if flags & _LOCK_HORIZON else None
            current = time.monotonic()
            elapsed = current - _last_render if _last_render else 0.0
            dt = min(elapsed, 0.05) if 0.0 < elapsed <= 0.25 else 0.0
            _last_render = current
            # The first frame of a push has no elapsed time; apply the focus with the first move.
            focus = _focus if dt > 0 and not commands else None
            if focus is not None:
                _focus = None
            # A view command establishes a new camera before any rotation.
            step_axes = (0.0,) * 6 if commands else axes
            if apply_view(viewport, step_axes, dt, commands, _pivot, focus, vertical):
                # Camera changes need a redraw when the user isn't moving the mouse.
                viewport.refresh()
                _memory.moved(step_axes, min(dt, 0.04))
                if any(axes):
                    _report('已应用六轴相机输入。')
        except Exception:
            _end_gesture()
            _memory.forget()
            _report('相机更新失败：' + traceback.format_exc())


def _end_gesture():
    global _last_render, _pivot, _gesture, _focus, _vertical
    _last_render = _pivot = _focus = None
    _vertical = None
    _gesture = False


class _DocumentHandler(adsk.core.DocumentEventHandler):
    def notify(self, args):
        global _consumed_epoch, _consumed_gesture, _consumed_motion
        _invalidate()
        _end_gesture()
        _memory.forget()
        _consumed_epoch = _consumed_gesture = _consumed_motion = None


def run(context):
    global _app, _handler, _document_handler, _event, _worker, _stop, _ready
    try:
        _app = adsk.core.Application.get()
        ctypes.set_last_error(0)
        _ready = _kernel.CreateEventW(None, True, False, _READY_NAME)
        if not _ready:
            raise ctypes.WinError(ctypes.get_last_error())
        if ctypes.get_last_error() == 183:
            _kernel.CloseHandle(_ready)
            _ready = None
            raise RuntimeError('SpaceKat Fusion 已在运行或就绪标志已被占用。')
        _event = _app.registerCustomEvent(_EVENT_ID)
        if not _event:
            raise RuntimeError('无法注册 Fusion 输入事件。')
        _handler = _InputHandler()
        if not _event.add(_handler):
            raise RuntimeError('无法绑定 Fusion 输入事件。')
        try:
            _document_handler = _DocumentHandler()
            if not _app.documentActivated.add(_document_handler):
                _document_handler = None
                _report('无法监听文档切换。')
        except Exception:
            _document_handler = None
            _report('无法监听文档切换。')
        _stop = threading.Event()
        _worker = threading.Thread(target=_run_reader, name='SpaceKat Fusion input', daemon=True)
        _worker.start()
        if not _kernel.SetEvent(_ready):
            raise ctypes.WinError(ctypes.get_last_error())
    except Exception:
        if _app:
            _report('启动失败：' + traceback.format_exc())
        stop(context)


def stop(context):
    global _app, _handler, _document_handler, _event, _worker, _stop, _ready, _pending, _frame, _last_render, _pivot, _consumed_epoch, _consumed_gesture, _consumed_motion
    if _ready:
        _kernel.ResetEvent(_ready)
    if _stop:
        _stop.set()
    if _worker:
        _worker.join()
    if _event and _handler:
        try:
            _event.remove(_handler)
        except Exception:
            pass
    if _app and _document_handler:
        try:
            _app.documentActivated.remove(_document_handler)
        except Exception:
            pass
    if _app and _event:
        try:
            _app.unregisterCustomEvent(_EVENT_ID)
        except Exception:
            pass
    if _ready:
        _kernel.CloseHandle(_ready)
    with _lock:
        _frame = None
        _pending = False
    _end_gesture()
    _memory.forget()
    _consumed_epoch = _consumed_gesture = _consumed_motion = None
    _ready = _worker = _stop = _handler = _document_handler = _event = _app = None
