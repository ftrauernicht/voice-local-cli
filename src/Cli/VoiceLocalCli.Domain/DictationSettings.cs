namespace VoiceLocalCli.Domain;

/// <summary>
/// The tunable parameters dictate.py accepts, mirrored here so the UI layer can collect
/// them without depending on anything outside the domain. Defaults match dictate.py's own
/// argparse defaults (see src/engine/CONTRACT.md) -- kept in sync by hand for now; if this
/// drifts, the engine's own --help output is the source of truth.
/// </summary>
/// <param name="Microphone">Device name passed through to ffmpeg's dshow input.</param>
/// <param name="PauseSeconds">Silence duration that closes off a chunk. Higher keeps a
/// sentence spoken with short thinking pauses in one chunk (better sentences, slightly more
/// latency); lower is snappier but splits mid-sentence more often.</param>
/// <param name="VadAggressiveness">0 (least aggressive at detecting silence) to 3 (most).</param>
/// <param name="MaxBufferSeconds">Safety-net chunk length for a pause-free monologue.</param>
/// <param name="Backend">"auto", "cpu", or "gpu".</param>
/// <param name="Language">Whisper language code, e.g. "de".</param>
/// <param name="StaleAfterSeconds">Seconds of no file growth before the recording is
/// considered finished.</param>
/// <param name="FocusGuard">"on" (default) suppresses typing when the focused window changed
/// since a chunk started, so text can't land in the wrong window; it relaxes automatically
/// over Remote Desktop. "off" always types -- the manual override for an RDP setup the
/// automatic detection doesn't catch.</param>
/// <param name="RdpTypeDelaySeconds">Per-character pause when typing over Remote Desktop, so
/// the keystroke burst isn't dropped or reordered on its way through the RDP client. Only
/// applies in an RDP context; local typing is unaffected. Raise it on a slow connection if
/// characters still get lost.</param>
public sealed record DictationSettings(
    string Microphone,
    double PauseSeconds = 1.0,
    int VadAggressiveness = 2,
    double MaxBufferSeconds = 15.0,
    string Backend = "auto",
    string Language = "de",
    double StaleAfterSeconds = 16.0,
    string FocusGuard = "on",
    double RdpTypeDelaySeconds = 0.01);
