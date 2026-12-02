"""Tests for _cuda_backend.py's detection/fallback logic -- never loads a real model or
touches a real GPU."""
import sys
from unittest.mock import MagicMock, patch

import _cuda_backend as cu


class TestIsGpuPresent:
    def test_true_when_a_cuda_device_is_reported(self, monkeypatch):
        fake_ctranslate2 = MagicMock()
        fake_ctranslate2.get_cuda_device_count.return_value = 1
        monkeypatch.setitem(sys.modules, "ctranslate2", fake_ctranslate2)
        assert cu.is_gpu_present() is True

    def test_false_when_no_cuda_device_is_reported(self, monkeypatch):
        fake_ctranslate2 = MagicMock()
        fake_ctranslate2.get_cuda_device_count.return_value = 0
        monkeypatch.setitem(sys.modules, "ctranslate2", fake_ctranslate2)
        assert cu.is_gpu_present() is False

    def test_false_when_ctranslate2_not_importable(self, monkeypatch):
        import builtins

        real_import = builtins.__import__

        def fake_import(name, *a, **k):
            if name == "ctranslate2":
                raise ImportError("no ctranslate2")
            return real_import(name, *a, **k)

        monkeypatch.setattr(builtins, "__import__", fake_import)
        assert cu.is_gpu_present() is False

    def test_false_when_device_count_raises(self, monkeypatch):
        fake_ctranslate2 = MagicMock()
        fake_ctranslate2.get_cuda_device_count.side_effect = RuntimeError("no driver")
        monkeypatch.setitem(sys.modules, "ctranslate2", fake_ctranslate2)
        assert cu.is_gpu_present() is False


class TestTryLoadModel:
    @staticmethod
    def _model_with_working_warm_up():
        # faster-whisper's transcribe() returns (segments_generator, info); the warm-up
        # unpacks and consumes it, so the mock must yield a real 2-tuple whose first element
        # is an iterable with at least one segment (so the consume loop actually runs).
        model = MagicMock()
        model.transcribe.return_value = (iter([MagicMock()]), MagicMock())
        return model

    def test_returns_the_model_on_success(self):
        fake_model = self._model_with_working_warm_up()
        with patch("faster_whisper.WhisperModel", return_value=fake_model) as mock_cls:
            result = cu.try_load_model("small")
        assert result is fake_model
        mock_cls.assert_called_once_with("small", device="cuda", compute_type="float16")

    def test_runs_a_warm_up_inference_before_returning(self):
        # The warm-up forces cuBLAS/cuDNN to load during this availability check instead of
        # at the first real transcription, so transcribe() must have been called here.
        fake_model = self._model_with_working_warm_up()
        with patch("faster_whisper.WhisperModel", return_value=fake_model):
            cu.try_load_model("small")
        fake_model.transcribe.assert_called_once()

    def test_returns_none_and_warns_when_warm_up_inference_fails(self, capsys, monkeypatch):
        # Regression for "cublas64_12.dll is not found": the model constructs fine (driver
        # present), but the first compute fails because the cuBLAS/cuDNN runtime is missing.
        # That must surface here as a clean fallback, not crash the real transcription later.
        monkeypatch.setattr(cu, "is_gpu_present", lambda: True)
        failing_model = MagicMock()
        failing_model.transcribe.side_effect = RuntimeError(
            "Library cublas64_12.dll is not found or cannot be loaded"
        )
        with patch("faster_whisper.WhisperModel", return_value=failing_model):
            result = cu.try_load_model("small")
        assert result is None
        assert "falling back" in capsys.readouterr().err

    def test_returns_none_without_warning_when_no_gpu_at_all(self, capsys, monkeypatch):
        monkeypatch.setattr(cu, "is_gpu_present", lambda: False)
        with patch("faster_whisper.WhisperModel", side_effect=RuntimeError("no cuda device")):
            result = cu.try_load_model("small")
        assert result is None
        # The common case (no NVIDIA GPU at all) must stay silent -- warning here on every
        # single machine without one would be noise, not a useful signal.
        assert capsys.readouterr().err == ""

    def test_returns_none_and_warns_when_gpu_present_but_load_fails(self, capsys, monkeypatch):
        monkeypatch.setattr(cu, "is_gpu_present", lambda: True)
        with patch("faster_whisper.WhisperModel", side_effect=RuntimeError("cuDNN not found")):
            result = cu.try_load_model("small")
        assert result is None
        assert "falling back" in capsys.readouterr().err
