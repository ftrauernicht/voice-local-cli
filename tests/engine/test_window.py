"""Tests for _window.py's RDP detection. The composition logic is tested by mocking the two
private ctypes wrappers; the wrappers themselves are exercised with real calls that only
assert a bool comes back (a hosted runner is never an RDP session, so the value is stable)."""
import _window as w


class TestIsRemoteSession:
    def test_true_when_metric_nonzero(self, monkeypatch):
        monkeypatch.setattr(w, "_remote_session_metric", lambda: 1)
        assert w.is_remote_session() is True

    def test_false_when_metric_zero(self, monkeypatch):
        monkeypatch.setattr(w, "_remote_session_metric", lambda: 0)
        assert w.is_remote_session() is False

    def test_false_when_metric_raises(self, monkeypatch):
        def boom():
            raise OSError("no user32")

        monkeypatch.setattr(w, "_remote_session_metric", boom)
        assert w.is_remote_session() is False


class TestForegroundIsRdpClient:
    def test_true_for_exact_mstsc_class(self, monkeypatch):
        monkeypatch.setattr(w, "_foreground_class", lambda: "TscShellContainerClass")
        assert w.foreground_is_rdp_client() is True

    def test_true_for_tsc_prefixed_class(self, monkeypatch):
        monkeypatch.setattr(w, "_foreground_class", lambda: "TscShellAxHost")
        assert w.foreground_is_rdp_client() is True

    def test_false_for_an_ordinary_window(self, monkeypatch):
        monkeypatch.setattr(w, "_foreground_class", lambda: "Chrome_WidgetWin_1")
        assert w.foreground_is_rdp_client() is False

    def test_false_when_there_is_no_foreground(self, monkeypatch):
        monkeypatch.setattr(w, "_foreground_class", lambda: "")
        assert w.foreground_is_rdp_client() is False

    def test_false_when_lookup_raises(self, monkeypatch):
        def boom():
            raise OSError("no foreground")

        monkeypatch.setattr(w, "_foreground_class", boom)
        assert w.foreground_is_rdp_client() is False


class TestInRdpContext:
    def test_true_when_own_session_is_remote(self, monkeypatch):
        monkeypatch.setattr(w, "is_remote_session", lambda: True)
        monkeypatch.setattr(w, "foreground_is_rdp_client", lambda: False)
        assert w.in_rdp_context() is True

    def test_true_when_focus_is_the_rdp_client(self, monkeypatch):
        monkeypatch.setattr(w, "is_remote_session", lambda: False)
        monkeypatch.setattr(w, "foreground_is_rdp_client", lambda: True)
        assert w.in_rdp_context() is True

    def test_false_when_neither_signal_fires(self, monkeypatch):
        monkeypatch.setattr(w, "is_remote_session", lambda: False)
        monkeypatch.setattr(w, "foreground_is_rdp_client", lambda: False)
        assert w.in_rdp_context() is False


class TestRealCallsDoNotCrash:
    """Exercise the real ctypes wrappers (not mocked) so their argtype setup is validated;
    a hosted runner is not an RDP session, so these just have to return a bool."""

    def test_is_remote_session_returns_bool(self):
        assert isinstance(w.is_remote_session(), bool)

    def test_foreground_is_rdp_client_returns_bool(self):
        assert isinstance(w.foreground_is_rdp_client(), bool)

    def test_in_rdp_context_returns_bool(self):
        assert isinstance(w.in_rdp_context(), bool)
