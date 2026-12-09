using System.Diagnostics;

using Spectre.Console;

using Velopack;
using Velopack.Locators;

using VoiceLocalCli.Application.Ports;
using VoiceLocalCli.Application.UseCases;
using VoiceLocalCli.Domain;
using VoiceLocalCli.Infrastructure;
using VoiceLocalCli.Ui.Console;

// Must run before anything else: when launched by a Velopack-produced installer/updater
// with special hook arguments (first-run, after-update, uninstall, ...), this handles
// them and exits immediately -- it must never run any later code in that case. A no-op
// for a normal launch (dotnet run, or a real install's normal start).
VelopackApp.Build().Run();

AnsiConsole.Write(new FigletText("voice-local-cli").Color(new Color(0x58, 0xA6, 0xFF)));
AnsiConsole.MarkupLine("[grey]Local, offline voice dictation -- speak, and the text types into whatever window has focus.[/]\n");

var updateChecker = new VelopackUpdateChecker();
bool isInstalled = updateChecker.IsInstalled;
AvailableUpdate? availableUpdate = await CheckForUpdateWithTimeoutAsync(updateChecker).ConfigureAwait(false);
if (availableUpdate is not null)
{
    AnsiConsole.MarkupLine($"[#58A6FF]Update available:[/] v{availableUpdate.Version.EscapeMarkup()} -- see Settings to update.\n");
}

ISettingsStore settingsStore = new JsonSettingsStore();

// Both fall back to a bundled copy next to this exe when there's no checkout above it --
// see RepositoryLayout's own doc comment for the two shapes this app can run in.
string engineRoot;
string scriptsRoot;
try
{
    engineRoot = RepositoryLayout.FindEngineRoot();
    scriptsRoot = RepositoryLayout.FindScriptsRoot();
}
catch (InvalidOperationException ex)
{
    AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
    return 1;
}

string venvRoot = RepositoryLayout.EngineVenvRoot(engineRoot, isInstalled);
string pythonExecutable = RepositoryLayout.EnginePythonExecutable(venvRoot);
string? ffmpegExecutable = ResolveFfmpegPath();
string recordingsBaseDirectory = RepositoryLayout.RecordingsBaseDirectory(isInstalled);
string? currentVersion = updateChecker.CurrentVersion;

IReadOnlyList<EnvironmentCheckItem> environmentChecks = EnvironmentCheck.Collect(
    scriptsRoot, pythonExecutable, ffmpegExecutable, DescribeVenvStaleness(venvRoot, pythonExecutable));
EnvironmentCheck.Print(environmentChecks);

if (HasBlockingErrors(environmentChecks, ffmpegExecutable))
{
    // A dev checkout without a built venv/ffmpeg is a deliberate state (the developer just
    // hasn't run Setup.ps1 yet) -- only an installed copy, which has no other way to reach
    // Setup.ps1 on its own, gets offered an automatic bootstrap.
    if (!isInstalled || !OfferEngineBootstrap(engineRoot, scriptsRoot, venvRoot, currentVersion))
    {
        return 1;
    }

    ffmpegExecutable = ResolveFfmpegPath();
    environmentChecks = EnvironmentCheck.Collect(
        scriptsRoot, pythonExecutable, ffmpegExecutable, DescribeVenvStaleness(venvRoot, pythonExecutable));
    EnvironmentCheck.Print(environmentChecks);

    if (HasBlockingErrors(environmentChecks, ffmpegExecutable))
    {
        return 1;
    }
}

if (ffmpegExecutable is null)
{
    // Can never trigger on its own -- HasBlockingErrors above already guarantees this --
    // it exists only to narrow the type for the compiler's nullable analysis below, which
    // can't follow that invariant through the helper function.
    return 1;
}

OrchestratorMode? modeArgument = ParseModeArgument(args);
if (modeArgument is not null)
{
    // --mode bypass (desktop shortcuts): run once and exit -- no menu involved, so there's
    // nothing to loop back to.
    return await RunSelectedModeAsync(modeArgument.Value, engineRoot, scriptsRoot, pythonExecutable, ffmpegExecutable, recordingsBaseDirectory, settingsStore).ConfigureAwait(false);
}

const string reTranscribeChoice = "Re-transcribe a recording";
const string settingsChoice = "Settings";
const string exitChoice = "Exit";

while (true)
{
    string selection = AnsiConsole.Prompt(
        new SelectionPrompt<string>()
            .Title("What do you want to do?")
            .AddChoiceGroup("Modes", ["Dictate", "Live", "Call"])
            .AddChoices(reTranscribeChoice, settingsChoice, exitChoice));

    if (selection == exitChoice)
    {
        return 0;
    }

    if (selection == reTranscribeChoice)
    {
        await RunReTranscribeAsync(engineRoot, scriptsRoot, pythonExecutable, ffmpegExecutable, recordingsBaseDirectory, settingsStore).ConfigureAwait(false);
        continue;
    }

    if (selection == settingsChoice)
    {
        await RunSettingsMenuAsync(updateChecker, availableUpdate, settingsStore, isInstalled, engineRoot, scriptsRoot, venvRoot).ConfigureAwait(false);
        continue;
    }

    if (!Enum.TryParse(selection, out OrchestratorMode selectedMode))
    {
        // The "Modes" group header itself isn't a real choice -- selecting it (if Spectre
        // even allows that) just redraws the menu instead of crashing on a bad Enum.Parse.
        continue;
    }

    await RunSelectedModeAsync(selectedMode, engineRoot, scriptsRoot, pythonExecutable, ffmpegExecutable, recordingsBaseDirectory, settingsStore).ConfigureAwait(false);
}

static bool HasBlockingErrors(IReadOnlyList<EnvironmentCheckItem> items, string? ffmpegExecutable) =>
    items.Any(item => item.Status == EnvironmentCheckStatus.Error) || ffmpegExecutable is null;

// Dictate uses the plain "mic" device, Live/Call the mixed "call" bus -- see
// Set-AudioDevices.ps1's own doc comment for the distinction. Resolved here, not inside
// each RunXAsync, since all three need it the same way: use what's already configured,
// or configure it now via the real script (see ResolveDevice's own doc comment).
static async Task<int> RunSelectedModeAsync(OrchestratorMode mode, string engineRoot, string scriptsRoot, string pythonExecutable, string ffmpegExecutable, string recordingsBaseDirectory, ISettingsStore settingsStore)
{
    string devicePurpose = mode == OrchestratorMode.Dictate ? "mic" : "call";
    string device = ResolveDevice(scriptsRoot, devicePurpose);
    OrchestratorSettings orchestratorSettings = await settingsStore.LoadAsync().ConfigureAwait(false);

    return mode switch
    {
        OrchestratorMode.Dictate => await RunDictateAsync(engineRoot, pythonExecutable, ffmpegExecutable, device, recordingsBaseDirectory, orchestratorSettings.RecordingsDirectory, orchestratorSettings.DictationFocusGuard, orchestratorSettings.DictationRdpTypeDelaySeconds).ConfigureAwait(false),
        OrchestratorMode.Live => await RunLiveAsync(engineRoot, pythonExecutable, ffmpegExecutable, device, recordingsBaseDirectory, orchestratorSettings.RecordingsDirectory).ConfigureAwait(false),
        OrchestratorMode.Call => await RunCallAsync(engineRoot, scriptsRoot, pythonExecutable, ffmpegExecutable, device, recordingsBaseDirectory, orchestratorSettings.RecordingsDirectory).ConfigureAwait(false),
        _ => 1,
    };
}

static async Task<int> RunDictateAsync(string engineRoot, string pythonExecutable, string ffmpegExecutable, string microphone, string recordingsBaseDirectory, string? recordingsDirectoryOverride, string focusGuard, double rdpTypeDelaySeconds)
{
    var settings = new DictationSettings(Microphone: microphone, FocusGuard: focusGuard, RdpTypeDelaySeconds: rdpTypeDelaySeconds);
    var session = new DictationSession(
        new RealProcessLauncher(),
        ffmpegExecutable,
        pythonExecutable,
        RepositoryLayout.EngineScript(engineRoot, "dictate.py"),
        RepositoryLayout.RecordingsDirectory(recordingsBaseDirectory, recordingsDirectoryOverride));

    var view = new DictationView();
    session.PhaseChanged += view.OnPhaseChanged;
    session.TranscriptReceived += view.OnTranscriptReceived;
    session.EngineStatusReceived += view.OnEngineStatusReceived;
    session.UnrecognizedEngineOutput += line =>
        AnsiConsole.MarkupLine($"[yellow]Unrecognized engine output, ignored by the UI:[/] {line.EscapeMarkup()}");

    bool stopRequested = false;
    bool sessionEnded = false;
    using var cancellation = new CancellationTokenSource();

    ConsoleCtrlHandler.Register(() =>
    {
        stopRequested = true;
        session.StopAsync().GetAwaiter().GetResult();
    });

    Task keyWatcher = WatchForEscapeAsync(() => stopRequested, () => sessionEnded, v => stopRequested = v);

    string logPath = session.Start(settings);
    AnsiConsole.MarkupLine($"[grey]Transcript log: {logPath.EscapeMarkup()}[/]\n");

    await view.RunAsync(() => stopRequested, () => sessionEnded, cancellation.Token);

    if (stopRequested)
    {
        await session.StopAsync();
    }

    await keyWatcher;
    AnsiConsole.MarkupLine("\n[green]Dictation finished.[/]");
    return 0;
}

static async Task<int> RunLiveAsync(string engineRoot, string pythonExecutable, string ffmpegExecutable, string microphone, string recordingsBaseDirectory, string? recordingsDirectoryOverride)
{
    PrintCallConsentWarning();

    var settings = new LiveTranscriptSettings(Microphone: microphone);
    var session = new LiveTranscriptSession(
        new RealProcessLauncher(),
        ffmpegExecutable,
        pythonExecutable,
        RepositoryLayout.EngineScript(engineRoot, "transcribe_live.py"),
        RepositoryLayout.RecordingsDirectory(recordingsBaseDirectory, recordingsDirectoryOverride));

    var view = new LiveTranscriptView();
    session.PhaseChanged += view.OnPhaseChanged;
    session.TranscriptReceived += view.OnTranscriptReceived;
    session.EngineStatusReceived += view.OnEngineStatusReceived;
    session.UnrecognizedEngineOutput += line =>
        AnsiConsole.MarkupLine($"[yellow]Unrecognized engine output, ignored by the UI:[/] {line.EscapeMarkup()}");

    bool stopRequested = false;
    bool sessionEnded = false;
    using var cancellation = new CancellationTokenSource();

    ConsoleCtrlHandler.Register(() =>
    {
        stopRequested = true;
        session.StopAsync().GetAwaiter().GetResult();
    });

    Task keyWatcher = WatchForEscapeAsync(() => stopRequested, () => sessionEnded, v => stopRequested = v);

    string outPath = session.Start(settings);
    AnsiConsole.MarkupLine($"[grey]Live transcript: {outPath.EscapeMarkup()}[/]\n");

    await view.RunAsync(() => stopRequested, () => sessionEnded, cancellation.Token);

    if (stopRequested)
    {
        await session.StopAsync();
    }

    await keyWatcher;
    AnsiConsole.MarkupLine("\n[green]Live transcript finished.[/]");
    return 0;
}

static async Task<int> RunCallAsync(string engineRoot, string scriptsRoot, string pythonExecutable, string ffmpegExecutable, string microphone, string recordingsBaseDirectory, string? recordingsDirectoryOverride)
{
    PrintCallConsentWarning();

    var settings = new CallRecordingSettings(Microphone: microphone);
    var session = new CallRecordingSession(
        new RealProcessLauncher(),
        ffmpegExecutable,
        pythonExecutable,
        RepositoryLayout.EngineScript(engineRoot, "transcribe.py"),
        RepositoryLayout.RecordingsDirectory(recordingsBaseDirectory, recordingsDirectoryOverride));

    session.UnrecognizedEngineOutput += line =>
        AnsiConsole.MarkupLine($"[yellow]Unrecognized engine output, ignored by the UI:[/] {line.EscapeMarkup()}");

    bool stopRequested = false;
    bool windowClosing = false;
    using var cancellation = new CancellationTokenSource();

    ConsoleCtrlHandler.Register(() =>
    {
        // Only the quick, bounded recording-stop path here -- a full transcription pass
        // can take minutes, far longer than Windows gives a CTRL_CLOSE_EVENT handler
        // before killing the process regardless. The raw recording stays on disk either
        // way (see StopRecordingOnlyAsync's own doc comment).
        windowClosing = true;
        stopRequested = true;
        session.StopRecordingOnlyAsync().GetAwaiter().GetResult();
    });

    Task keyWatcher = WatchForEscapeAsync(() => stopRequested, () => false, v => stopRequested = v);

    DateTimeOffset startedAt = DateTimeOffset.Now;
    string audioPath = session.StartRecording(settings);
    AnsiConsole.MarkupLine($"[grey]Recording to: {audioPath.EscapeMarkup()}[/]\n");

    await AnsiConsole.Live(BuildRecordingLayout(startedAt))
        .StartAsync(async ctx =>
        {
            while (!stopRequested && !cancellation.IsCancellationRequested)
            {
                ctx.UpdateTarget(BuildRecordingLayout(startedAt));
                ctx.Refresh();
                await Task.Delay(TimeSpan.FromMilliseconds(150), cancellation.Token).ConfigureAwait(false);
            }

            ctx.UpdateTarget(BuildRecordingLayout(startedAt));
            ctx.Refresh();
        })
        .ConfigureAwait(false);

    await keyWatcher;

    if (windowClosing)
    {
        return 0;
    }

    string? hfToken = await ResolveHfTokenAsync(scriptsRoot).ConfigureAwait(false);
    if (hfToken is null)
    {
        AnsiConsole.MarkupLine("[grey]No Hugging Face token found -- transcribing without speaker diarization. See README.md.[/]");
    }

    string? transcriptOutputPath = null;
    await AnsiConsole.Status().StartAsync("Transcribing...", async ctx =>
    {
        session.PhaseChanged += phase => ctx.Status(phase switch
        {
            "transcribing_full" => "Transcribing the recording...",
            "diarizing_speakers" => "Identifying speakers...",
            "finished" => "Finishing up...",
            _ => phase,
        });
        // The engine's own stderr prose is more specific than the coarse phase labels and,
        // for a long call, is the only sign it's still working rather than hung -- show the
        // latest line as the live status.
        session.EngineStatusReceived += status => ctx.Status(status.EscapeMarkup());
        transcriptOutputPath = await session.StopAndTranscribeAsync(hfToken, cancellation.Token).ConfigureAwait(false);
    }).ConfigureAwait(false);

    if (transcriptOutputPath is not null)
    {
        AnsiConsole.MarkupLine($"\n[green]Done:[/] {transcriptOutputPath.EscapeMarkup()}");
    }
    else
    {
        AnsiConsole.MarkupLine("\n[yellow]Transcription did not finish -- the engine exited before writing a transcript (see its output above). The recording is still on disk; you can run transcribe.py against it directly.[/]");
    }

    return 0;
}

// Re-run transcribe.py against an already-recorded WAV picked from the recordings folder --
// the recovery path for a call whose transcription never completed (e.g. one that tripped
// the old 20-minute cap before v0.1.7), and a general "transcribe this file again" action.
// Reuses CallRecordingSession's transcription half (same engine, events, no timeout) with no
// ffmpeg recording step; see CallRecordingSession.TranscribeExistingAsync.
static async Task<int> RunReTranscribeAsync(string engineRoot, string scriptsRoot, string pythonExecutable, string ffmpegExecutable, string recordingsBaseDirectory, ISettingsStore settingsStore)
{
    OrchestratorSettings orchestratorSettings = await settingsStore.LoadAsync().ConfigureAwait(false);
    string recordingsDirectory = RepositoryLayout.RecordingsDirectory(recordingsBaseDirectory, orchestratorSettings.RecordingsDirectory);

    List<FileInfo> recordings = [.. Directory.EnumerateFiles(recordingsDirectory, "*.wav")
        .Select(path => new FileInfo(path))
        .OrderByDescending(file => file.LastWriteTime)];

    if (recordings.Count == 0)
    {
        AnsiConsole.MarkupLine($"[yellow]No recordings (*.wav) found in[/] {recordingsDirectory.EscapeMarkup()}\n");
        return 0;
    }

    const string backChoice = "Back";
    var labelToPath = new Dictionary<string, string>();
    List<string> choices = [];
    foreach (FileInfo file in recordings)
    {
        bool hasTranscript = File.Exists(Path.ChangeExtension(file.FullName, ".txt"));
        string sizeMb = (file.Length / (1024.0 * 1024.0)).ToString("0.#");
        string label = $"{file.Name}  ({sizeMb} MB, {file.LastWriteTime:yyyy-MM-dd HH:mm}){(hasTranscript ? "  -- transcript exists" : "  -- no transcript yet")}";
        labelToPath[label] = file.FullName;
        choices.Add(label);
    }

    choices.Add(backChoice);

    string chosen = AnsiConsole.Prompt(
        new SelectionPrompt<string>()
            .Title("Which recording do you want to (re-)transcribe?")
            .PageSize(15)
            .UseConverter(choice => choice.EscapeMarkup())
            .AddChoices(choices));

    if (chosen == backChoice)
    {
        return 0;
    }

    string audioPath = labelToPath[chosen];
    string transcriptPath = Path.ChangeExtension(audioPath, ".txt");
    if (File.Exists(transcriptPath))
    {
        AnsiConsole.MarkupLine($"[grey]An existing transcript will be overwritten:[/] {transcriptPath.EscapeMarkup()}");
    }

    string? hfToken = await ResolveHfTokenAsync(scriptsRoot).ConfigureAwait(false);
    if (hfToken is null)
    {
        AnsiConsole.MarkupLine("[grey]No Hugging Face token found -- transcribing without speaker diarization. See README.md.[/]");
    }

    var session = new CallRecordingSession(
        new RealProcessLauncher(),
        ffmpegExecutable,
        pythonExecutable,
        RepositoryLayout.EngineScript(engineRoot, "transcribe.py"),
        recordingsDirectory);

    session.UnrecognizedEngineOutput += line =>
        AnsiConsole.MarkupLine($"[yellow]Unrecognized engine output, ignored by the UI:[/] {line.EscapeMarkup()}");

    AnsiConsole.MarkupLine($"[grey]Transcribing:[/] {audioPath.EscapeMarkup()}\n");

    string? transcriptOutputPath = null;
    using var cancellation = new CancellationTokenSource();
    await AnsiConsole.Status().StartAsync("Transcribing...", async ctx =>
    {
        session.PhaseChanged += phase => ctx.Status(phase switch
        {
            "transcribing_full" => "Transcribing the recording...",
            "diarizing_speakers" => "Identifying speakers...",
            "finished" => "Finishing up...",
            _ => phase,
        });
        // The engine's own stderr prose is the only sign a long transcription is still working
        // rather than hung -- show its latest line as the live status, exactly like Call mode.
        session.EngineStatusReceived += status => ctx.Status(status.EscapeMarkup());
        transcriptOutputPath = await session.TranscribeExistingAsync(
            audioPath,
            new CallRecordingSettings(Microphone: string.Empty),
            hfToken,
            cancellation.Token).ConfigureAwait(false);
    }).ConfigureAwait(false);

    if (transcriptOutputPath is not null)
    {
        AnsiConsole.MarkupLine($"\n[green]Done:[/] {transcriptOutputPath.EscapeMarkup()}\n");
    }
    else
    {
        AnsiConsole.MarkupLine("\n[yellow]Transcription did not finish -- the engine exited before writing a transcript (see its output above). The recording is still on disk.[/]\n");
    }

    return 0;
}

// Shown right before Live/Call actually starts recording -- both modes capture a mixed
// call-audio bus (the remote party included, e.g. everyone in a Microsoft Teams meeting),
// unlike Dictate, which only ever records the operator's own microphone. See the matching
// callout in README.md; this is the same warning surfaced where it can't be missed, not a
// duplicate decision -- the actual legal/consent judgment call stays with the operator.
static void PrintCallConsentWarning()
{
    var panel = new Panel(new Markup(
        "This mode records and transcribes the [bold]full audio of a call[/] -- everyone on it, " +
        "not just you (e.g. everyone in a Microsoft Teams meeting).\n" +
        "In Germany, recording or transcribing another person's spoken words without their " +
        "knowledge is a criminal offense under [bold]§ 201 StGB[/], and similar consent " +
        "requirements exist in most other jurisdictions.\n\n" +
        "[bold]Only use this with the explicit, informed consent of everyone on the call.[/]"))
        .Header("[red bold]Warning -- this records other people[/]")
        .BorderColor(Color.Red)
        .Expand();

    AnsiConsole.Write(panel);
    AnsiConsole.WriteLine();
}

static Layout BuildRecordingLayout(DateTimeOffset startedAt)
{
    TimeSpan elapsed = DateTimeOffset.Now - startedAt;
    var header = new Panel(new Markup($"\U0001F442 [#58A6FF]Recording[/]  [grey]{elapsed:hh\\:mm\\:ss}[/]"))
        .Header("voice-local-cli -- Call")
        .Expand();
    var footer = new Markup("[grey]Press[/] [bold]Esc[/] [grey]to stop and start transcribing.[/]");
    return LiveLayoutRenderer.Build(header, [], "Recording -- nothing to transcribe until you stop.", footer);
}

// Watches for the Esc keypress on a background thread and calls requestStop when it's
// pressed, exiting once either stopRequested or sessionEnded is already true (set from
// elsewhere, e.g. ConsoleCtrlHandler or the engine finishing on its own) -- shared by all
// three modes' flows. Delegates to ConsoleEscapeWatcher (reads the real console input
// buffer directly) rather than System.Console.KeyAvailable/ReadKey -- see that class's
// own doc comment for why: confirmed live, with the console actually focused, that
// System.Console's own key reading just doesn't see the keypress under this terminal.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static Task WatchForEscapeAsync(Func<bool> stopRequested, Func<bool> sessionEnded, Action<bool> requestStop) =>
    Task.Run(() => ConsoleEscapeWatcher.Watch(stopRequested, sessionEnded, () => requestStop(true)));

static async Task<string?> ResolveHfTokenAsync(string scriptsRoot)
{
    string scriptPath = Path.Combine(scriptsRoot, "Get-HfToken.ps1");
    if (!File.Exists(scriptPath))
    {
        return null;
    }

    var startInfo = new ProcessStartInfo
    {
        FileName = "powershell.exe",
        RedirectStandardOutput = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    startInfo.ArgumentList.Add("-NoProfile");
    startInfo.ArgumentList.Add("-NonInteractive");
    startInfo.ArgumentList.Add("-File");
    startInfo.ArgumentList.Add(scriptPath);
    startInfo.ArgumentList.Add("-Quiet");

    using Process? process = Process.Start(startInfo);
    if (process is null)
    {
        return null;
    }

    string output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
    await process.WaitForExitAsync().ConfigureAwait(false);
    string token = output.Trim();
    return token.Length > 0 ? token : null;
}

// Returns the already-configured device for `purpose` ("mic" or "call"), or runs
// Set-AudioDevices.ps1 -- the real, interactive picker script, not a free-text prompt --
// if nothing is configured yet. Falls back to a plain text prompt only if the script
// itself didn't end up producing a value (e.g. it couldn't find ffmpeg, or the user
// closed it without finishing).
static string ResolveDevice(string scriptsRoot, string purpose)
{
    string? configured = RepositoryLayout.ConfiguredDevice(scriptsRoot, purpose);
    if (configured is not null)
    {
        return configured;
    }

    string label = purpose == "mic" ? "microphone" : "call-audio";
    AnsiConsole.MarkupLine($"[grey]No {label} device configured yet -- running Set-AudioDevices.ps1...[/]\n");
    RunSetAudioDevicesInteractively(scriptsRoot);

    configured = RepositoryLayout.ConfiguredDevice(scriptsRoot, purpose);
    return configured ?? AnsiConsole.Ask<string>($"{label} device name (the exact ffmpeg/dshow name):");
}

// Runs Set-AudioDevices.ps1 with no stdio redirection at all, so it inherits this
// process's own console directly -- its Read-Host prompts work exactly as if it had been
// run by hand in this same window, instead of needing a separate PowerShell window the
// way the README used to describe.
static void RunSetAudioDevicesInteractively(string scriptsRoot) =>
    RunPowerShellScriptInteractively(Path.Combine(scriptsRoot, "Set-AudioDevices.ps1"));

// Shared with RunSetAudioDevicesInteractively/the engine bootstrap below: no stdio
// redirection, so a script's Read-Host (including -AsSecureString, hidden-input prompts
// like Save-HfToken.ps1's) behaves exactly as if it had been run by hand in this same
// window. Returns the script's own exit code (1 if the script itself couldn't be found).
static int RunPowerShellScriptInteractively(string scriptPath, IEnumerable<string>? arguments = null)
{
    if (!File.Exists(scriptPath))
    {
        AnsiConsole.MarkupLine($"[red]Could not find {scriptPath.EscapeMarkup()}.[/]");
        return 1;
    }

    var startInfo = new ProcessStartInfo
    {
        FileName = "powershell.exe",
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(scriptPath)!,
    };
    startInfo.ArgumentList.Add("-NoProfile");
    startInfo.ArgumentList.Add("-File");
    startInfo.ArgumentList.Add(scriptPath);
    foreach (string argument in arguments ?? [])
    {
        startInfo.ArgumentList.Add(argument);
    }

    using Process? process = Process.Start(startInfo);
    process?.WaitForExit();
    return process?.ExitCode ?? 1;
}

static string? ResolveFfmpegPath() => ResolveOnPath("ffmpeg.exe");

static string? ResolveOnPath(string executableName)
{
    string? pathVariable = Environment.GetEnvironmentVariable("PATH");
    if (pathVariable is null)
    {
        return null;
    }

    foreach (string directory in pathVariable.Split(Path.PathSeparator))
    {
        string candidate = Path.Combine(directory, executableName);
        if (File.Exists(candidate))
        {
            return candidate;
        }
    }

    return null;
}

static OrchestratorMode? ParseModeArgument(string[] commandLineArgs)
{
    for (int i = 0; i < commandLineArgs.Length - 1; i++)
    {
        if (commandLineArgs[i] == "--mode" &&
            Enum.TryParse(commandLineArgs[i + 1], ignoreCase: true, out OrchestratorMode parsed))
        {
            return parsed;
        }
    }

    return null;
}

// Non-null only for an installed copy with a present-but-stamped venv whose stamp doesn't
// match the version currently running -- see RepositoryLayout.StampedVenvVersion. Returns
// null (nothing to say) for a missing venv entirely -- that's EnvironmentCheck's Error
// case, not this informational one -- and for dev mode, where venvs are never stamped.
static string? DescribeVenvStaleness(string venvRoot, string pythonExecutable)
{
    if (!File.Exists(pythonExecutable))
    {
        return null;
    }

    string? stampedVersion = RepositoryLayout.StampedVenvVersion(venvRoot);
    return stampedVersion is null
        ? null
        : $"{pythonExecutable} (bootstrapped for v{stampedVersion})";
}

// Offers to run the bundled Setup.ps1 for an installed copy whose engine venv is missing
// or whose ffmpeg isn't on PATH -- the one thing an installed app has no other way to
// reach, since there's no checkout to run Setup.ps1 from by hand. Never silent: asks
// first, then runs with full visible output (winget prompts, pip's own progress).
static bool OfferEngineBootstrap(string engineRoot, string scriptsRoot, string venvRoot, string? currentVersion)
{
    AnsiConsole.MarkupLine("[#D29922]This installed copy needs a one-time setup step (installs ffmpeg and the Python speech engine) before it can run any mode.[/]");
    if (!AnsiConsole.Confirm("Run setup now?"))
    {
        AnsiConsole.MarkupLine($"[grey]Skipped -- re-launch and confirm when you're ready.[/]");
        return false;
    }

    return RunEngineBootstrap(engineRoot, scriptsRoot, venvRoot, currentVersion);
}

static bool RunEngineBootstrap(string engineRoot, string scriptsRoot, string venvRoot, string? currentVersion)
{
    string setupScript = Path.Combine(scriptsRoot, "Setup.ps1");
    int exitCode = RunPowerShellScriptInteractively(setupScript, ["-EngineDir", engineRoot, "-VenvDir", venvRoot]);
    if (exitCode != 0)
    {
        AnsiConsole.MarkupLine("[red]Setup did not finish successfully -- see the output above.[/]");
        return false;
    }

    if (currentVersion is not null)
    {
        RepositoryLayout.StampVenvVersion(venvRoot, currentVersion);
    }

    AnsiConsole.MarkupLine("[green]Setup finished.[/]");
    return true;
}

static async Task RunSettingsMenuAsync(IUpdateChecker updateChecker, AvailableUpdate? availableUpdate, ISettingsStore settingsStore, bool isInstalled, string engineRoot, string scriptsRoot, string venvRoot)
{
    const string createShortcutsChoice = "Create desktop shortcuts";
    const string changeDevicesChoice = "Change audio devices";
    const string setFolderChoice = "Set recordings/transcripts folder";
    const string setFocusGuardChoice = "Dictation focus guard (RDP)";
    const string setRdpDelayChoice = "Dictation typing speed over RDP";
    const string setHfTokenChoice = "Set Hugging Face token";
    const string repairEngineChoice = "Repair engine setup";
    const string backChoice = "Back";

    string? updateChoice = availableUpdate is null ? null : $"Update to v{availableUpdate.Version}";
    List<string> choices = [createShortcutsChoice, changeDevicesChoice, setFolderChoice, setFocusGuardChoice, setRdpDelayChoice, setHfTokenChoice];
    if (isInstalled)
    {
        // Only meaningful for an installed copy -- a dev checkout runs Setup.ps1 by hand,
        // and always against its own live src/engine, never a bootstrapped-and-stamped venv.
        choices.Add(repairEngineChoice);
    }

    if (updateChoice is not null)
    {
        choices.Add(updateChoice);
    }

    choices.Add(backChoice);

    string selection = AnsiConsole.Prompt(
        new SelectionPrompt<string>()
            .Title("Settings")
            .AddChoices(choices));

    if (selection == createShortcutsChoice)
    {
        CreateShortcuts(isInstalled);
    }
    else if (selection == changeDevicesChoice)
    {
        ChangeAudioDevices();
    }
    else if (selection == setFolderChoice)
    {
        await SetRecordingsFolderAsync(settingsStore).ConfigureAwait(false);
    }
    else if (selection == setFocusGuardChoice)
    {
        await SetFocusGuardAsync(settingsStore).ConfigureAwait(false);
    }
    else if (selection == setRdpDelayChoice)
    {
        await SetRdpTypeDelayAsync(settingsStore).ConfigureAwait(false);
    }
    else if (selection == setHfTokenChoice)
    {
        SetHuggingFaceToken();
    }
    else if (selection == repairEngineChoice)
    {
        RunEngineBootstrap(engineRoot, scriptsRoot, venvRoot, updateChecker.CurrentVersion);
    }
    else if (selection == updateChoice)
    {
        await AnsiConsole.Status().StartAsync(
            "Downloading update...",
            _ => updateChecker.DownloadAndApplyUpdateAsync()).ConfigureAwait(false);
    }
}

static void ChangeAudioDevices()
{
    string scriptsRoot;
    try
    {
        scriptsRoot = RepositoryLayout.FindScriptsRoot();
    }
    catch (InvalidOperationException ex)
    {
        AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
        return;
    }

    RunSetAudioDevicesInteractively(scriptsRoot);
}

static void SetHuggingFaceToken()
{
    string scriptsRoot;
    try
    {
        scriptsRoot = RepositoryLayout.FindScriptsRoot();
    }
    catch (InvalidOperationException ex)
    {
        AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
        return;
    }

    RunPowerShellScriptInteractively(Path.Combine(scriptsRoot, "Save-HfToken.ps1"));
}

static async Task SetRecordingsFolderAsync(ISettingsStore settingsStore)
{
    OrchestratorSettings current = await settingsStore.LoadAsync().ConfigureAwait(false);
    string currentDisplay = string.IsNullOrWhiteSpace(current.RecordingsDirectory)
        ? "(default)"
        : current.RecordingsDirectory;
    AnsiConsole.MarkupLine($"[grey]Current: {currentDisplay.EscapeMarkup()}[/]");

    string input = AnsiConsole.Ask("New folder (leave blank to reset to the default):", string.Empty);
    string? newValue = string.IsNullOrWhiteSpace(input) ? null : input.Trim();

    await settingsStore.SaveAsync(current with { RecordingsDirectory = newValue }).ConfigureAwait(false);
    AnsiConsole.MarkupLine(newValue is null
        ? "[green]Reset to the default.[/]"
        : $"[green]Saved:[/] {newValue.EscapeMarkup()}");
}

static async Task SetFocusGuardAsync(ISettingsStore settingsStore)
{
    OrchestratorSettings current = await settingsStore.LoadAsync().ConfigureAwait(false);
    AnsiConsole.MarkupLine($"[grey]Current: {current.DictationFocusGuard.EscapeMarkup()}[/]");
    AnsiConsole.MarkupLine(
        "[grey]\"on\" won't type into a window that stole focus after a chunk started, and relaxes "
        + "automatically over Remote Desktop. \"off\" always types -- turn it off if dictation won't "
        + "type inside your RDP session and the automatic detection isn't catching it.[/]");

    string choice = AnsiConsole.Prompt(
        new SelectionPrompt<string>()
            .Title("Dictation focus guard")
            .AddChoices("on", "off"));

    await settingsStore.SaveAsync(current with { DictationFocusGuard = choice }).ConfigureAwait(false);
    AnsiConsole.MarkupLine($"[green]Saved:[/] {choice}");
}

static async Task SetRdpTypeDelayAsync(ISettingsStore settingsStore)
{
    OrchestratorSettings current = await settingsStore.LoadAsync().ConfigureAwait(false);
    int currentMs = (int)Math.Round(current.DictationRdpTypeDelaySeconds * 1000);
    AnsiConsole.MarkupLine($"[grey]Current: {currentMs} ms per character[/]");
    AnsiConsole.MarkupLine(
        "[grey]Only applies when typing over Remote Desktop. A higher delay is more reliable on a "
        + "slow connection -- fewer dropped or duplicated characters -- but types out slower. It has "
        + "no effect on local typing.[/]");

    string[] labels = ["Fast (10 ms, default)", "Medium (20 ms)", "Slow (30 ms)", "Off (0 ms) -- only if typing locally"];
    double[] values = [0.01, 0.02, 0.03, 0.0];
    string choice = AnsiConsole.Prompt(
        new SelectionPrompt<string>()
            .Title("Dictation typing speed over RDP")
            .AddChoices(labels));

    double seconds = values[Array.IndexOf(labels, choice)];
    await settingsStore.SaveAsync(current with { DictationRdpTypeDelaySeconds = seconds }).ConfigureAwait(false);
    AnsiConsole.MarkupLine($"[green]Saved:[/] {choice}");
}

static async Task<AvailableUpdate?> CheckForUpdateWithTimeoutAsync(IUpdateChecker updateChecker)
{
    if (!updateChecker.IsInstalled)
    {
        return null;
    }

    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    try
    {
        return await updateChecker.CheckForUpdateAsync(timeout.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        // GitHub unreachable or just slow -- never worth blocking startup over, see
        // IUpdateChecker's own doc comment on why a failed check is never fatal.
        return null;
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static int CreateShortcuts(bool isInstalled)
{
    DesktopShortcutLaunchTarget launchTarget;
    string iconsDirectory;

    if (isInstalled)
    {
        if (!VelopackLocator.IsCurrentSet)
        {
            AnsiConsole.MarkupLine("[red]Could not determine where this installed copy lives.[/]");
            return 1;
        }

        IVelopackLocator locator = VelopackLocator.Current;
        if (locator.AppContentDir is not { } appContentDir || locator.ThisExeRelativePath is not { } exeRelativePath)
        {
            AnsiConsole.MarkupLine("[red]Could not determine where this installed copy lives.[/]");
            return 1;
        }

        string exePath = Path.Combine(appContentDir, exeRelativePath);
        launchTarget = new DesktopShortcutLaunchTarget(exePath, string.Empty, appContentDir);
        iconsDirectory = Path.Combine(appContentDir, "Assets", "icons");
    }
    else
    {
        string repositoryRoot;
        try
        {
            repositoryRoot = RepositoryLayout.FindRepositoryRootForShortcuts();
        }
        catch (InvalidOperationException ex)
        {
            AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
            return 1;
        }

        string? dotnetExecutable = ResolveOnPath(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (dotnetExecutable is null)
        {
            AnsiConsole.MarkupLine("[red]Could not find dotnet on PATH.[/]");
            return 1;
        }

        string projectPath = Path.Combine(repositoryRoot, "src", "Cli", "VoiceLocalCli.Ui.Console");
        launchTarget = new DesktopShortcutLaunchTarget(dotnetExecutable, $"run --project \"{projectPath}\" --", repositoryRoot);
        iconsDirectory = Path.Combine(projectPath, "Assets", "icons");
    }

    string desktopDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    var useCase = new CreateDesktopShortcutsUseCase(new RealShortcutWriter());
    IReadOnlyList<DesktopShortcutDefinition> created = useCase.Run(launchTarget, desktopDirectory, iconsDirectory);

    foreach (DesktopShortcutDefinition shortcut in created)
    {
        AnsiConsole.MarkupLine($"[green]Created[/] {shortcut.ShortcutPath.EscapeMarkup()}");
    }

    AnsiConsole.MarkupLine(isInstalled
        ? "\n[grey]Each shortcut launches this installed copy straight into its own mode.[/]"
        : "\n[grey]Each shortcut runs 'dotnet run' against this checkout -- if you move or delete this folder, re-run this menu item from the new location instead of expecting the old shortcuts to still work.[/]");
    return 0;
}
