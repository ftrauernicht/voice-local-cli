"""Live transcription: reads a WAV file that's still growing while being recorded, in
chunks, and prints new lines continuously, instead of only at the end like transcribe.py.

Deliberately without speaker diarization: per short chunk (a few seconds), pyannote's
results are too unreliable to be useful -- just timestamps, which is faster and avoids
that extra source of error. Diarization stays reserved for the final transcription
(transcribe.py), which sees the whole recording at once.

Uses an NVIDIA GPU via CUDA, or an Intel GPU via OpenVINO, automatically if available
(significantly faster than CPU, see README.md's "Supported optional GPU acceleration") --
otherwise faster-whisper/CPU as before, with no change for machines without either.
"""

import argparse
import sys
import time
import warnings
from pathlib import Path

import numpy as np

import _console as c
import _cuda_backend as cu
import _hotwords
import _openvino_backend as ov

warnings.filterwarnings("ignore")  # pyannote/numpy warnings would otherwise spam the live window

SAMPLE_RATE = 16000
BYTES_PER_SAMPLE = 2  # 16-bit mono, as recorded by the capture process
TRAILING_MARGIN_SECONDS = 1.0  # safety margin at the recording edge, in case a word there
# hasn't finished being spoken yet

# Live/Dictate model sizes. CPU stays on `small` for speed -- `large-v3-turbo` on CPU is too
# slow for a live stream. On an NVIDIA GPU (CUDA) there's no such constraint, so it runs the
# same large model Call mode uses, which recognizes words, casing and punctuation noticeably
# better. (The Intel/OpenVINO path already uses large-v3-turbo -- see load_backend.)
CPU_MODEL = "small"
CUDA_MODEL = "large-v3-turbo"

# A short context primer passed to faster-whisper as `initial_prompt`. Whisper treats
# initial_prompt as preceding transcript text, so phrasing it as natural, correctly
# punctuated text with umlauts biases the output toward the same style -- it measurably
# improves punctuation and casing, especially on the smaller CPU model. Language-keyed:
# nothing is forced on a language we don't have a primer for. This does NOT fix the old
# umlaut loss (that was the typing path, see _keystrokes.py); it improves recognition itself.
PROMPT_PRIMERS = {
    "de": (
        "Es folgt eine wörtliche Mitschrift auf Deutsch, mit vollständiger Zeichensetzung, "
        "korrekter Groß- und Kleinschreibung und den Umlauten ä, ö, ü und ß."
    ),
    "en": ("The following is a verbatim transcript in English, with full punctuation and correct capitalization."),
}

# How much of the running transcript to carry into the next chunk's initial_prompt, so a
# sentence split across a speech pause keeps its context instead of each chunk being
# transcribed cold (which is what makes pauses read as broken, capitalized fragments). Kept
# short on purpose: a long carried-over prompt raises the risk of the model repeating it.
CONTEXT_TAIL_CHARS = 160


def find_data_offset(path: Path) -> int:
    """Position where the actual samples start in the WAV file.

    Doesn't just assume a fixed 44 bytes (the usual minimal WAV header) -- more robust to
    actually look for the 'data' chunk marker, in case ffmpeg writes an extra chunk.
    """
    with open(path, "rb") as f:
        header = f.read(256)
    idx = header.find(b"data")
    if idx == -1:
        raise ValueError(f"No 'data' chunk found in the WAV header: {path}")
    return idx + 8  # 4 bytes "data" + 4 bytes chunk size


def available_frames(path: Path, data_offset: int) -> int:
    # The size ffmpeg writes into the header isn't reliable while it's still writing
    # (often only corrected on a clean close) -- so compute from the actual file size
    # instead, not wave.getnframes().
    size = path.stat().st_size
    return max(0, size - data_offset) // BYTES_PER_SAMPLE


def read_frame_range_bytes(path: Path, data_offset: int, start_frame: int, end_frame: int) -> bytes:
    """Raw PCM bytes without normalization -- for webrtcvad (needs raw int16 LE frames,
    not floats)."""
    with open(path, "rb") as f:
        f.seek(data_offset + start_frame * BYTES_PER_SAMPLE)
        return f.read((end_frame - start_frame) * BYTES_PER_SAMPLE)


def read_frame_range(path: Path, data_offset: int, start_frame: int, end_frame: int) -> np.ndarray:
    raw = read_frame_range_bytes(path, data_offset, start_frame, end_frame)
    return np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0


def load_backend(requested: str, language: str, hotwords: str = ""):
    """Selects and loads the transcription backend. Returns a samples -> text function.

    Priority for "auto"/"gpu": NVIDIA GPU via CUDA, then Intel GPU via OpenVINO, then CPU --
    see _cuda_backend.py's module doc for why CUDA's availability can only be confirmed by
    actually attempting to load a model, unlike OpenVINO's cheap up-front check.
    """
    if requested in ("auto", "gpu", "cuda"):
        cuda_model = cu.try_load_model(CUDA_MODEL)
        if cuda_model is not None:
            c.ok(f"GPU model ready (CUDA, {CUDA_MODEL}).")
            return _build_transcribe(cuda_model, language, hotwords)
        if requested == "cuda":
            c.warn("CUDA backend requested but not available -- falling back to CPU.")

    use_openvino = requested in ("auto", "gpu") and ov.is_available() and ov.ensure_model()
    if requested == "gpu" and not use_openvino:
        c.warn("GPU backend requested but not available -- falling back to CPU.")

    if use_openvino:
        try:
            c.info("Loading GPU pipeline (OpenVINO, large-v3-turbo) ...")
            pipeline = ov.load_pipeline()
            c.ok("GPU pipeline ready.")
            return lambda samples: ov.transcribe_chunk(pipeline, samples, language, hotwords)
        except Exception as exc:
            # A model that is present but corrupt/incomplete throws here, after ensure_model
            # already said yes -- fall back to CPU instead of crashing the whole session (this
            # module's docstring promises exactly that automatic, unobtrusive fallback).
            c.warn(f"GPU pipeline failed to load, falling back to CPU: {exc}")

    c.info(f"Loading CPU model ({CPU_MODEL}) ...")
    from faster_whisper import WhisperModel

    model = WhisperModel(CPU_MODEL, device="cpu", compute_type="int8")
    c.ok("CPU model ready.")
    return _build_transcribe(model, language, hotwords)


def _build_transcribe(model, language: str, hotwords: str):
    """Shared by the CPU and CUDA paths -- both load a faster_whisper.WhisperModel and call
    it the same way, only `device`/`compute_type` differ at load time.

    Passes a language primer plus a short rolling tail of the transcript so far as
    `initial_prompt` (for better punctuation/casing and continuity across pauses), while
    still passing `hotwords` separately -- faster-whisper merges both into the decoder prompt,
    they don't exclude each other (only `prefix` would). See PROMPT_PRIMERS / CONTEXT_TAIL_CHARS.
    """
    primer = PROMPT_PRIMERS.get(language, "")
    context = {"tail": ""}  # running transcript tail, carried across chunks for continuity

    def transcribe_fn(samples):
        initial_prompt = f"{primer} {context['tail']}".strip()
        kwargs = {}
        if hotwords:
            kwargs["hotwords"] = hotwords
        if initial_prompt:
            kwargs["initial_prompt"] = initial_prompt
        segments, _info = model.transcribe(samples, language=language, vad_filter=True, **kwargs)
        text = " ".join(s.text.strip() for s in segments).strip()
        if text:
            context["tail"] = f"{context['tail']} {text}".strip()[-CONTEXT_TAIL_CHARS:]
        return text

    return transcribe_fn


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("audio", type=Path, help="WAV file currently being written by ffmpeg")
    parser.add_argument("--interval", type=float, default=8.0, help="Seconds between two chunks")
    parser.add_argument(
        "--backend",
        choices=["auto", "cpu", "gpu", "cuda"],
        default="auto",
        help="auto = NVIDIA GPU (CUDA) if available, else Intel GPU (OpenVINO), else CPU (default)",
    )
    parser.add_argument("--language", default="de")
    parser.add_argument(
        "--stale-after",
        type=float,
        default=20.0,
        help="Recording is considered finished after this many seconds without file growth",
    )
    parser.add_argument("--out", type=Path, help="Transcript file (default: WAV path with .live.txt)")
    args = parser.parse_args()

    out_path = args.out or args.audio.with_suffix(".live.txt")
    transcribe = load_backend(args.backend, args.language, _hotwords.load_hotword_string())

    while not args.audio.exists():
        time.sleep(0.5)
    while True:
        try:
            if args.audio.stat().st_size > 256:
                break
        except FileNotFoundError:
            pass
        time.sleep(0.5)
    data_offset = find_data_offset(args.audio)

    processed_frames = 0
    last_size = -1
    last_growth_time = time.time()
    margin_frames = int(TRAILING_MARGIN_SECONDS * SAMPLE_RATE)

    c.info(f"Live transcript running ({args.interval:.0f}s chunks) -> {out_path}\n")
    c.state("recording")

    with out_path.open("w", encoding="utf-8") as out_file:
        while True:
            time.sleep(args.interval)

            try:
                cur_size = args.audio.stat().st_size
            except FileNotFoundError:
                break

            if cur_size != last_size:
                last_size = cur_size
                last_growth_time = time.time()
            elif time.time() - last_growth_time > args.stale_after:
                c.info("No new data anymore -- recording appears to have ended.")
                break

            total_frames = available_frames(args.audio, data_offset)
            safe_end = total_frames - margin_frames
            if safe_end <= processed_frames:
                continue

            samples = read_frame_range(args.audio, data_offset, processed_frames, safe_end)
            processed_frames = safe_end
            if samples.size == 0 or np.abs(samples).max() < 0.01:
                continue  # practically silence, don't bother the model

            c.state("transcribing_chunk")
            text = transcribe(samples)
            if not text:
                c.state("recording")
                continue

            line = f"{time.strftime('%H:%M:%S')} {text}"
            print(line)
            sys.stdout.flush()
            out_file.write(line + "\n")
            out_file.flush()
            c.state("recording")

    c.state("finished")
    c.ok("Live transcript finished.")


if __name__ == "__main__":
    main()
