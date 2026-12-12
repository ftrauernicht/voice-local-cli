"""Tests for _keystrokes.py: the Unicode SendInput keystroke builder and the pyautogui
fallback. Never injects real keystrokes -- user32.SendInput is replaced with a recording
fake, so the INPUT structs it would send are inspected in-process instead of hitting the
real desktop."""
import ctypes
import sys
import types

import pytest

import _keystrokes as t

KEYEVENTF_KEYUP = 0x0002
KEYEVENTF_UNICODE = 0x0004


class _FakeSendInput:
    """Stands in for user32.SendInput: records the (count, INPUT array, cbSize) of each call
    and, by default, reports that it injected every event (success)."""

    def __init__(self, return_override=None):
        self.calls = []
        self.return_override = return_override

    def __call__(self, count, array, cbsize):
        self.calls.append((count, array, cbsize))
        return self.return_override if self.return_override is not None else count


@pytest.fixture
def fake_sendinput(monkeypatch):
    fake = _FakeSendInput()
    monkeypatch.setattr(ctypes.windll.user32, "SendInput", fake)
    return fake


class TestEventsForText:
    def test_two_events_per_bmp_character(self):
        events = t._events_for_text("ab")
        assert len(events) == 4  # a keydown + keyup for each of two characters

    def test_keydown_then_keyup_with_the_right_flags(self):
        events = t._events_for_text("a")
        down, up = events
        assert down.union.ki.wScan == ord("a")
        assert down.union.ki.dwFlags == KEYEVENTF_UNICODE
        assert up.union.ki.wScan == ord("a")
        assert up.union.ki.dwFlags == KEYEVENTF_UNICODE | KEYEVENTF_KEYUP

    def test_umlaut_is_carried_by_its_own_code_point(self):
        # The whole point: ä (U+00E4) survives as itself, not dropped the way the old
        # US-keyboard table did.
        events = t._events_for_text("ä")
        assert len(events) == 2
        assert events[0].union.ki.wScan == 0x00E4

    def test_non_bmp_character_becomes_a_surrogate_pair(self):
        # U+1F600 is outside the BMP, so UTF-16 encodes it as two code units -> four events,
        # which Windows reassembles on the receiving side.
        events = t._events_for_text("\U0001F600")
        assert len(events) == 4
        assert events[0].union.ki.wScan == 0xD83D
        assert events[2].union.ki.wScan == 0xDE00


class TestTypeTextUnicode:
    def test_sends_one_call_with_correct_count_and_cbsize(self, fake_sendinput):
        t.type_text("aä")
        assert len(fake_sendinput.calls) == 1
        count, array, cbsize = fake_sendinput.calls[0]
        assert count == 4  # two characters, keydown+keyup each
        # The classic SendInput-does-nothing bug is a wrong cbSize -- lock it to sizeof(INPUT).
        assert cbsize == ctypes.sizeof(t.INPUT)
        assert len(array) == 4

    def test_empty_text_is_a_no_op(self, fake_sendinput):
        t.type_text("")
        assert fake_sendinput.calls == []

    def test_sendinput_direct_empty_does_not_call_the_api(self, fake_sendinput):
        t._type_with_sendinput("")
        assert fake_sendinput.calls == []

    def test_raises_when_sendinput_injects_fewer_than_requested(self, monkeypatch):
        monkeypatch.setattr(ctypes.windll.user32, "SendInput", _FakeSendInput(return_override=0))
        with pytest.raises(OSError, match="SendInput injected 0 of"):
            t.type_text("hi")


class TestPacedTypingOverRdp:
    def test_sends_one_call_per_character_with_a_sleep_between(self, fake_sendinput, monkeypatch):
        sleeps = []
        monkeypatch.setattr(t.time, "sleep", lambda s: sleeps.append(s))

        t.type_text("aä", per_key_delay=0.01)

        # One SendInput call per character (keydown+keyup each), not a single batch, so the
        # RDP channel isn't flooded.
        assert [count for count, _array, _cbsize in fake_sendinput.calls] == [2, 2]
        assert sleeps == [0.01, 0.01]

    def test_zero_delay_keeps_the_single_batch(self, fake_sendinput, monkeypatch):
        sleeps = []
        monkeypatch.setattr(t.time, "sleep", lambda s: sleeps.append(s))

        t.type_text("aä", per_key_delay=0.0)

        assert len(fake_sendinput.calls) == 1
        assert fake_sendinput.calls[0][0] == 4
        assert sleeps == []


class TestTypeTextPyautoguiFallback:
    def test_delegates_to_pyautogui_write_and_disables_failsafe(self, monkeypatch, fake_sendinput):
        calls = []
        fake_module = types.ModuleType("pyautogui")
        fake_module.FAILSAFE = True
        fake_module.write = lambda text, **kwargs: calls.append(text)
        monkeypatch.setitem(sys.modules, "pyautogui", fake_module)

        t.type_text("hä", method="pyautogui")

        assert calls == ["hä"]
        assert fake_module.FAILSAFE is False
        # The fallback path must not also go through SendInput.
        assert fake_sendinput.calls == []
