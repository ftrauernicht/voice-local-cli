namespace VoiceLocalCli.Domain;

/// <summary>
/// Persisted, machine-specific orchestrator settings -- not part of the repo, stored under
/// <c>%LOCALAPPDATA%\voice-local-cli\</c> (see <c>Application.Ports.ISettingsStore</c>).
/// </summary>
/// <param name="RecordingsDirectory">Where recordings/transcripts are written. Null means
/// the default (the repository's own <c>recordings\</c> folder).</param>
/// <param name="DictationFocusGuard">Dictate's focus-change guard: "on" (default, relaxes
/// automatically over Remote Desktop) or "off" (always type). Passed through to dictate.py's
/// <c>--focus-guard</c>. See <see cref="DictationSettings.FocusGuard"/>.</param>
/// <param name="DictationRdpTypeDelaySeconds">Per-character typing pause over Remote Desktop,
/// passed through to dictate.py's <c>--rdp-type-delay</c>. See
/// <see cref="DictationSettings.RdpTypeDelaySeconds"/>.</param>
public sealed record OrchestratorSettings(
    string? RecordingsDirectory = null,
    string DictationFocusGuard = "on",
    double DictationRdpTypeDelaySeconds = 0.01);
