"""Remote-Desktop (RDP) detection for Dictate mode, isolated from dictate.py so the
OS-specific ctypes calls can be mocked in tests.

Dictate's focus-change guard and its window-title lookup both misbehave over RDP: the title
is read with a synchronous call that waits on the target window (and stalls during an RDP
connect/disconnect), and the guard then false-suppresses typing when detection returns
nothing. dictate.active_window_title() uses in_rdp_context() to short-circuit to a cheap
placeholder over RDP instead, which both avoids the stall and lets the guard pass (both
before/after labels are then equal). See dictate.py --focus-guard.

Two independent signals, because the engine can run in either place:
- is_remote_session(): the engine's *own* session is a Remote Desktop session
  (SM_REMOTESESSION) -- true when the tool runs inside the machine you RDP into.
- foreground_is_rdp_client(): the focused window is the Remote Desktop client (mstsc) --
  true when the tool runs on the local console and you type into the RDP window.
Either one is treated as "we're dictating over RDP"; a missed detection just means the guard
stays active, and the manual --focus-guard off is the fallback for that case.
"""

import ctypes

SM_REMOTESESSION = 0x1000

# Top-level window class of the Remote Desktop client (mstsc). Matched by prefix too, since
# mstsc uses a few "Tsc*" classes depending on windowed/full-screen state.
_RDP_CLIENT_CLASSES = ("TscShellContainerClass",)

try:  # Windows only; a non-Windows import leaves the functions returning safe defaults.
    _USER32 = ctypes.windll.user32
    _USER32.GetForegroundWindow.restype = ctypes.c_void_p
    _USER32.GetClassNameW.argtypes = (ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_int)
    _USER32.GetClassNameW.restype = ctypes.c_int
    _USER32.GetSystemMetrics.argtypes = (ctypes.c_int,)
    _USER32.GetSystemMetrics.restype = ctypes.c_int
except (AttributeError, OSError):  # pragma: no cover - not reachable on the Windows target
    _USER32 = None


def _remote_session_metric() -> int:
    return _USER32.GetSystemMetrics(SM_REMOTESESSION)


def _foreground_class() -> str:
    hwnd = _USER32.GetForegroundWindow()
    if not hwnd:
        return ""
    buffer = ctypes.create_unicode_buffer(256)
    _USER32.GetClassNameW(hwnd, buffer, len(buffer))
    return buffer.value


def is_remote_session() -> bool:
    """Whether the engine's own session is a Remote Desktop session."""
    try:
        return _remote_session_metric() != 0
    except Exception:
        return False


def foreground_is_rdp_client() -> bool:
    """Whether the focused window is the Remote Desktop client (mstsc)."""
    try:
        cls = _foreground_class()
    except Exception:
        return False
    return cls in _RDP_CLIENT_CLASSES or cls.startswith("Tsc")


def in_rdp_context() -> bool:
    """True if dictation is happening over Remote Desktop by either signal (see module doc)."""
    return is_remote_session() or foreground_is_rdp_client()
