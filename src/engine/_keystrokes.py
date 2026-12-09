"""Types Unicode text into whatever window currently has focus, as synthetic keystrokes,
without ever touching the clipboard.

Replaces the old pyautogui.write() path, which mapped every character through a table fixed
to a US keyboard layout and so silently dropped German umlauts (ä/ö/ü/ß) and most
punctuation. The text always reached the log file correctly (Whisper recognizes it fine) --
it was only lost on the way into the focused window. This module is purely about that last
step; it does not change recognition.

The mechanism is the Windows SendInput API with KEYEVENTF_UNICODE: each character is injected
by its Unicode code point instead of a key position, so it is independent of the active
keyboard layout and covers ä/ö/ü/ß and arbitrary punctuation. This is the same approach
AutoHotkey and pynput use internally.

An earlier hand-rolled SendInput attempt (2026-10-09) injected nothing at all in a terminal
multiplexer. By far the most common reason SendInput silently injects nothing is a wrong
`cbSize` argument -- the call then returns 0 and does nothing. This module therefore declares
the full INPUT struct (the whole union, not just KEYBDINPUT) so `sizeof(INPUT)` is correct,
sends a keydown *and* a keyup per code unit, handles surrogate pairs for non-BMP characters,
and raises if SendInput reports it injected fewer events than requested, so a failure is
visible instead of silent.

pyautogui is kept as an explicit fallback (`type_text(text, method="pyautogui")`) for the
rare window SendInput can't reach -- so this is never worse than before, only better by
default. See dictate.py's --type-method and docs/MANUAL_VERIFICATION.md.

One batch of events is injected in a single SendInput call, which is atomic and lossless on
a local desktop. Over Remote Desktop it is not: mstsc has to translate and forward every
KEYEVENTF_UNICODE event across the RDP channel, and a burst with no spacing gets dropped and
reordered (lost word-starts, duplicated fragments). `per_key_delay` paces the injection --
one character's events per call with a short sleep between -- so the channel keeps up. The
caller passes a non-zero delay only over RDP (see dictate.py), leaving the fast single-batch
path untouched locally.
"""

import ctypes
import time
from ctypes import wintypes

INPUT_KEYBOARD = 1
KEYEVENTF_KEYUP = 0x0002
KEYEVENTF_UNICODE = 0x0004

# Win32 ULONG_PTR is a pointer-sized unsigned integer, not a pointer -- c_size_t matches its
# width on both 32- and 64-bit. Getting this wrong throws off sizeof(INPUT) and thus cbSize.
ULONG_PTR = ctypes.c_size_t


class _MOUSEINPUT(ctypes.Structure):
    _fields_ = [
        ("dx", wintypes.LONG),
        ("dy", wintypes.LONG),
        ("mouseData", wintypes.DWORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ULONG_PTR),
    ]


class _KEYBDINPUT(ctypes.Structure):
    _fields_ = [
        ("wVk", wintypes.WORD),
        ("wScan", wintypes.WORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ULONG_PTR),
    ]


class _HARDWAREINPUT(ctypes.Structure):
    _fields_ = [
        ("uMsg", wintypes.DWORD),
        ("wParamL", wintypes.WORD),
        ("wParamH", wintypes.WORD),
    ]


class _INPUTUNION(ctypes.Union):
    _fields_ = [("mi", _MOUSEINPUT), ("ki", _KEYBDINPUT), ("hi", _HARDWAREINPUT)]


class INPUT(ctypes.Structure):
    # The full union (not just KEYBDINPUT) so sizeof(INPUT) equals what SendInput's cbSize
    # expects -- a too-small cbSize is the classic reason SendInput injects nothing at all.
    _fields_ = [("type", wintypes.DWORD), ("union", _INPUTUNION)]


def _key_event(code_unit: int, key_up: bool) -> INPUT:
    """One KEYEVENTF_UNICODE keyboard event for a single UTF-16 code unit."""
    flags = KEYEVENTF_UNICODE | (KEYEVENTF_KEYUP if key_up else 0)
    event = INPUT()
    event.type = INPUT_KEYBOARD
    event.union.ki = _KEYBDINPUT(wVk=0, wScan=code_unit, dwFlags=flags, time=0, dwExtraInfo=0)
    return event


def _events_for_text(text: str) -> list[INPUT]:
    """A keydown+keyup event pair per UTF-16 code unit of `text`. A character outside the
    Basic Multilingual Plane becomes a surrogate pair -- two code units, four events -- which
    Windows reassembles into the original character on the receiving side."""
    events: list[INPUT] = []
    data = text.encode("utf-16-le")
    for i in range(0, len(data), 2):
        code_unit = data[i] | (data[i + 1] << 8)
        events.append(_key_event(code_unit, key_up=False))
        events.append(_key_event(code_unit, key_up=True))
    return events


def type_text(text: str, method: str = "unicode", per_key_delay: float = 0.0) -> None:
    """Types `text` into the currently focused window. `method` "unicode" (default) injects
    each character by its Unicode code point via SendInput; "pyautogui" uses the old
    pyautogui.write() path as a fallback. `per_key_delay` > 0 paces the Unicode path for
    Remote Desktop (see module doc); 0 sends one atomic batch. Never touches the clipboard."""
    if not text:
        return
    if method == "pyautogui":
        _type_with_pyautogui(text)
        return
    _type_with_sendinput(text, per_key_delay)


def _send_events(events: list[INPUT]) -> None:
    if not events:
        return
    array = (INPUT * len(events))(*events)
    sent = ctypes.windll.user32.SendInput(len(events), array, ctypes.sizeof(INPUT))
    if sent != len(events):
        # Fewer events than requested means the injection was (partly) rejected -- 0 is
        # usually a wrong cbSize or a more-privileged foreground window blocking input (UIPI).
        raise OSError(f"SendInput injected {sent} of {len(events)} events (last error {ctypes.get_last_error()})")


def _type_with_sendinput(text: str, per_key_delay: float = 0.0) -> None:
    if per_key_delay <= 0:
        _send_events(_events_for_text(text))
        return
    # Paced for Remote Desktop: one character's events per call (a surrogate pair stays
    # together), with a short sleep between, so the RDP channel doesn't drop or reorder them.
    for char in text:
        _send_events(_events_for_text(char))
        time.sleep(per_key_delay)


def _type_with_pyautogui(text: str) -> None:
    import pyautogui

    pyautogui.FAILSAFE = False
    pyautogui.write(text, interval=0.01)
