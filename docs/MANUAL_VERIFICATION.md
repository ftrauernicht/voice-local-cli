# Manual verification: VoiceLocalCli.Ui.Console

This orchestrator has not been run against a real microphone, a real window, or a real
desktop with its full interactive flow -- doing that would mean controlling the
operator's real desktop and typing into whatever window happens to have focus, which is
out of bounds for an unsupervised coding session. That caution does not extend to simply
launching the exe and watching it start, though: the WP3 build skipped even that, on the
reasoning above, and as a direct result shipped a crash-on-startup bug (see below) that
`dotnet build`/`dotnet test` had no way to catch, since nothing exercises `Program.cs`'s
top-level statements. Found only once the app was actually run, by hand, on 2026-10-08.
Launching the app non-interactively to confirm it doesn't crash immediately is cheap,
doesn't touch anything outside the terminal session running it, and should always be
done -- it's the full interactive session (real mic, real typing into focus) that needs
a human.

## What was verified for real

- **`dotnet build VoiceLocalCli.slnx`** and **`dotnet test --solution VoiceLocalCli.slnx`**:
  all src/ projects and both test projects build clean (0 warnings, 0 errors under
  `TreatWarningsAsErrors`), 52 tests pass (99%+ line coverage on the hexagonal core).
- **`dotnet format VoiceLocalCli.slnx --verify-no-changes`**: clean, the format gate would pass.
- **`dotnet run --project src\Cli\VoiceLocalCli.Ui.Console`, run directly on 2026-10-08**:
  caught two real crashes, both described in `docs/UI_THEME.md` ("Two real bugs this
  theme already caused") -- `Color.FromInt32(0x58A6FF)` throwing on the first line of
  `Main`, and the header markup interpolating a `Color`'s `ToString()` (`"(RGB=...)"`,
  not valid markup) instead of a hex string, which crashed Live and Dictate's live view
  the instant a real phase change arrived. Both fixed. The interactive
  `SelectionPrompt`/`TextPrompt` menu itself still can't be exercised from a
  non-interactive tool session (Spectre throws `NotSupportedException`/
  `InvalidOperationException` when it can't read real console input) -- that part still
  needs a human at a real keyboard, see below.
- **All three modes, end to end, with a real microphone, `--mode` bypassing the menu**:
  using a temporary env-var test seam (added, exercised, then fully reverted before
  committing -- never shipped) to bypass only the two things a non-interactive tool
  session structurally cannot do (the `SelectionPrompt`/`TextPrompt` menu, and
  `AnsiConsole.Live`/`Status`'s need for a real console cursor), each mode was run
  against the real `Headset Microphone (2- INZONE H9 II - Chat)` device for several
  seconds and confirmed to, for real:
  - **Dictate**: launch ffmpeg + dictate.py, run silently (no speech spoken, so
    `pyautogui.write` deliberately never fired -- this did not test real typing into a
    focused window, which still needs a human, see item 1 below), and exit 0 cleanly.
  - **Live**: launch ffmpeg (continuous capture, not segmented) + transcribe_live.py,
    produce a real 16kHz/mono WAV file Python's `wave` module opens cleanly (a correctly
    finalized header, not a hard-kill truncation), and exit 0 after the graceful stop.
  - **Call**: launch ffmpeg, stop it cleanly, correctly detect no `HF_TOKEN` and warn
    instead of failing, launch transcribe.py against the finished recording, relay its
    `transcribing_full` → `finished` phase events, and produce the final `.txt` output
    at exactly the path `StopAndTranscribeAsync` returned.
  - **Crash recovery**: when the app crashed (the markup bug, before it was fixed) partway
    through a Live session with ffmpeg and the engine both running, `Get-Process
    ffmpeg,python` afterward showed neither still running -- the Job Object backstop tore
    down the whole tree on an actual unhandled-exception crash, not just the earlier
    synthetic spike.

  `--mode dictate`/`live`/`call` (bypassing the menu, what the desktop shortcuts use) was
  also confirmed to correctly detect a missing Python venv or missing ffmpeg and fail with
  a clear, actionable message instead of crashing, before `scripts\Setup.ps1` had been run
  in this checkout.
- **The ffmpeg stdin-'q' stop mechanism**: spiked directly against the installed
  `Gyan.FFmpeg` build (the same one `scripts/Setup.ps1` installs) with a throwaway console
  app that launched `ffmpeg -f lavfi -i anullsrc=r=16000:cl=mono ...` (a synthetic silent
  source -- no real microphone involved), wrote `'q'` to its redirected stdin after 2
  seconds, and confirmed:
  - stderr showed ffmpeg's own `[q] command received. Exiting.` message,
  - the process exited with code 0 within the 5-second timeout (no kill-tree fallback needed),
  - the output WAV's RIFF header size field exactly matched the file size minus 8 bytes --
    a correctly finalized header, not a hard-kill truncation.

  This directly confirms `RealChildProcess`/`DictationSession.StopAsync`'s primary path
  works as designed against the real ffmpeg build this project uses, not just against
  documentation of ffmpeg's general Windows console-input behavior.

## What still needs a human running the real executable

1. **Run Dictate end to end with real speech.** `dotnet run --project
   src\Cli\VoiceLocalCli.Ui.Console`, pick "Dictate", enter the real microphone device
   name (from `Set-AudioDevices.ps1`'s output against `scripts/Setup.ps1`'s installed
   ffmpeg), speak, and confirm:
   - the header shows `Listening` → `Transcribing` → `Typing` transitioning live,
   - the scrolling transcript panel shows recognized text,
   - the text actually types into whatever window had focus when you started speaking.

   (The process plumbing underneath this -- launching ffmpeg/the engine, producing a
   real audio file, stopping cleanly -- is already confirmed for real, see above. What's
   left here is specifically the live view's visual correctness and real typing, neither
   of which an unsupervised session should exercise itself.)
2. **Press Esc and confirm a clean stop, in all three modes.** The log/transcript file
   should close properly; open Task Manager (or `Get-Process
   ffmpeg,python -ErrorAction SilentlyContinue` in PowerShell) and confirm neither
   `ffmpeg.exe` nor `python.exe` is still running. For Call mode specifically, also watch
   the "Transcribing..."/"Identifying speakers..." status spinner actually update as the
   phases change.
3. **Close the console window via the X button instead of Esc**, and repeat the Task
   Manager check. This is the specific bug this whole redesign exists to fix (an earlier
   PowerShell-based version left `ffmpeg` recording in the background for 35+ minutes
   after a window close) -- confirm the Job Object (`ProcessJobObject`) actually tears
   both children down. If this fails, `ConsoleCtrlHandler`'s `CTRL_CLOSE_EVENT` path and
   the Job Object fallback both need re-examining; don't assume the fix works from the
   code alone.
4. **Kill the orchestrator hard** (`Stop-Process` or Task Manager "End Task") while a
   session is running, and check again for orphaned `ffmpeg.exe`/`python.exe` processes.
   This specifically exercises the Job Object path alone (`ConsoleCtrlHandler` never runs
   on a hard kill).
5. **The GitHub-Dark-inspired color theme** (`DictationView`'s `AccentStyle`/etc.) is a
   judgment call on an underspecified "loosely GitHub-inspired" request -- look at it in a
   real terminal (Windows Terminal, and separately legacy `conhost` if that matters to
   you) and decide if it needs adjusting. The values are centralized in one place for
   exactly this reason.
6. **The hotword-review `input()` prompt** (dictate.py's end-of-session interactive
   question) is NOT currently bridged into the Spectre UI -- it still reads/writes the
   engine's own stdin/stdout directly, invisible to the orchestrator. If this matters for
   v1, see the "judgment calls" note in src/Cli's design: either redirect the engine's
   stdin too and surface the prompt as a Spectre `TextPrompt`, or explicitly suppress it
   for orchestrated runs. Deferred, not forgotten.
7. **Live and Call modes are now wired up** (2026-10-08, at Frank's explicit request to
   get all three working, not just Dictate) -- `LiveTranscriptSession`/
   `CallRecordingSession`, their own argument builders, and `LiveTranscriptView`/the
   Call-mode recording+transcribing views. End-to-end process/file-level behavior is
   confirmed for real (see above); still needs a human for the same reason item 1 does:
   watching the live view render correctly and, for Call mode, trying it with a real
   `HF_TOKEN` set (`Save-HfToken.ps1`) to confirm diarization actually runs and produces
   speaker labels, not just the no-token fallback path this session could safely test.
8. **"Create desktop shortcuts"** (the menu's fourth option) was verified mechanically --
   `DesktopShortcutPlanTests`/`CreateDesktopShortcutsUseCaseTests` cover the planning logic
   against a fake writer, and `RealShortcutWriter`'s `WScript.Shell` COM calls build and
   run without throwing -- but the resulting `.lnk` files have not been double-clicked for
   real. Run the menu option, then from the real Desktop:
   - confirm all three shortcuts appear with their distinct per-mode icons
     (`src/Cli/VoiceLocalCli.Ui.Console/Assets/icons/*.ico` -- placeholder art, not yet
     reviewed against the project's eventual brand direction in `docs/branding/`),
   - double-click each shortcut and confirm it launches the orchestrator straight into
     its own mode (no menu prompt), from this repository as its working directory --
     all three are real sessions now (see item 7), not a "coming soon" placeholder.
9. **The Velopack release pipeline is now confirmed against two real releases.**
   `v0.1.0` (2026-10-09) was the first `release.yml` run on a real `windows-latest`
   runner -- succeeded, but the installed `Setup.exe` crashed immediately (see item 17,
   ADR-0005). `v0.1.1` (2026-10-09, same day, after the fix and after the repo went
   public) confirmed the rest of this checklist for real:
   - `release.yml` succeeds on a real `windows-latest` runner, including the new
     engine/scripts/icons bundling step -- verified by downloading the published
     `.nupkg` and listing its contents, not just trusting a green checkmark.
   - The resulting GitHub Release's assets ARE consumable by
     `GithubSource`/`UpdateManager.CheckForUpdatesAsync()` from a real installed copy:
     the `v0.1.0` install already on this machine, pointed at the now-public repo,
     printed `Update available: v0.1.1 -- see Settings to update.` on a real launch --
     this needed the repo to be public first (unauthenticated `GithubSource` can't read
     a private repo's release assets, a constraint found and fixed by making the repo
     public on 2026-10-09, same day).

   Still not verified: actually choosing "Update to v0.1.1" in the Settings menu and
   confirming it downloads, applies, and restarts into the new version cleanly -- needs
   a human at a real keyboard to drive the `SelectionPrompt`, same class of limitation as
   every other interactive menu in this app.
10. **The Esc-to-stop fix (`ConsoleEscapeWatcher`, 2026-10-09) -- CONFIRMED WORKING**,
    live, by Frank, in the terminal it was originally broken in (screenshot evidence:
    "Dictation finished." printed and the process returned to the shell after pressing
    Esc). The bug it fixes was reported live: Esc did nothing while dictating, with the
    orchestrator's own console window actually focused -- ruling out the "wrong window
    has focus" explanation the original `System.Console.KeyAvailable`-based
    implementation's own try/catch assumed. The fix opens `CONIN$` directly and reads
    raw `INPUT_RECORD`s via `ReadConsoleInput`/`PeekConsoleInput`, bypassing whatever
    `System.Console`'s own redirect-detection heuristic was doing (a documented class of
    .NET bug under Windows Terminal/ConPTY).
11. **Device resolution now runs `Set-AudioDevices.ps1` interactively instead of asking
    for a device name as free text** (2026-10-09, also from live feedback), for
    whichever device (`mic` for Dictate, `call` for Live/Call) isn't already in
    `scripts/devices.local.json`. Verified for real: with no devices configured, `dotnet
    run -- --mode dictate` correctly detects that, launches `Set-AudioDevices.ps1`
    inheriting this process's own console, and the script's real device list (11 real
    devices on the machine this was tested on) renders correctly in the same window.
    Not verified: actually typing a selection into that inherited prompt and confirming
    the chosen device flows back into the session that follows -- needs a human to type
    a real number at the real prompt, see above for why this session's tools can't do
    that themselves.
12. **The Settings menu's "Set recordings/transcripts folder"** writes to
    `%LOCALAPPDATA%\voice-local-cli\orchestrator-settings.json` and was verified via
    `dotnet build`/`dotnet test` only (`JsonSettingsStore` is Infrastructure, excluded
    from the coverage gate the same as every other real-OS adapter here, see
    `tests/Cli.Tests/TESTING.md`) -- not run for real. Confirm it actually offers the
    current value, accepts a new path, and that the next Dictate/Live/Call session
    really writes its recordings there instead of the default `<repo>\recordings`.
13. **The main menu now loops instead of exiting after a session, and has an explicit
    "Exit" choice** (2026-10-09, reported live: after pressing Esc, the app returned to
    the shell instead of the menu, with no way back in short of relaunching). Dictate/
    Live/Call now sit under a `SelectionPrompt` choice group labelled "Modes" (Spectre's
    `AddChoiceGroup`), visually separated from "Settings"/"Exit" below it, per the same
    live feedback ("die Alltagsmodi und Exit und Settings... etwas besser visuell
    trennen"). Verified: `dotnet build`/`dotnet test` pass, and `--mode` (what the
    desktop shortcuts use) still runs once and exits -- unchanged, deliberately: a
    shortcut should do the one thing it was made for and close, not open a menu loop
    behind it. NOT verified: the interactive menu itself, since nothing about navigating
    a `SelectionPrompt` can be driven from a non-interactive tool session. In particular,
    confirm pressing Enter on the "Modes" group header itself (if that's even reachable)
    doesn't do anything surprising -- the code defensively falls through to redrawing the
    menu via `Enum.TryParse` rather than crashing, but that fallback path itself has
    never been exercised for real.
14. **Transcript lines now render as a muted meta line (time, and the focused window
    for Dictate) followed by the spoken text on its own line**, instead of one
    run-together line (reported live: "die Trennung zwischen welches Fenster ist gerade
    aktiv und dem eigentlichen Text" wasn't clear enough). The parsing regex was checked
    against both real line shapes this needs to handle (`HH:MM:SS [window] text` from
    dictate.py, `HH:MM:SS text` from transcribe_live.py) using .NET's own regex engine,
    confirming `Match.Groups[2].Success` is `false` (not an empty string) when the
    bracketed-window group doesn't apply, not just that the text visually looked right.
    `MaxVisibleLines` dropped from 12 to 8 entries to account for each one now taking
    2-3 terminal rows instead of 1. Not verified: how this actually looks in a real
    terminal, including whether 8 entries is now too few or still too many given a
    typical window height.
15. **Every launch now prints a startup environment check** (`EnvironmentCheck`,
    2026-10-09, from live feedback: the missing-Hugging-Face-token notice used to only
    surface after a whole Call recording had already finished, with no way to know
    beforehand). Lists Python/ffmpeg (required -- a missing one still exits with code 1,
    now gated by this same check instead of two separate inline failures) and the
    configured mic/call devices and Hugging Face token (optional, shown as "not set"
    rather than blocking). Also added a "Set Hugging Face token" item to the Settings
    menu, running `Save-HfToken.ps1` with inherited console stdio the same way "Change
    audio devices" already runs `Set-AudioDevices.ps1`. Verified for real: run directly
    against this checkout's actual state (a configured `devices.local.json`, no stored
    HF token, and -- in the non-interactive tool session this was run from -- `ffmpeg`
    not resolving on `PATH`), the table correctly showed each row's real status and the
    process exited 1 on the missing-ffmpeg row, matching the existing documented
    before-Setup.ps1 behavior in item 7 above, not a regression introduced here. Not
    verified: the table's column alignment/wrapping in an actual interactive terminal
    window (only confirmed through a piped, non-interactive capture, which does not
    necessarily reflect Spectre's real terminal-width detection -- same caveat as item 5),
    and the "Set Hugging Face token" menu item's `Read-Host -AsSecureString` prompt,
    which needs a human to type a real token at a real, inherited console prompt.
16. **Live and Call now print a consent/data-protection warning panel** before recording
    starts (`PrintCallConsentWarning`, 2026-10-09, requested live: these modes should
    warn explicitly that recording a call -- e.g. a Microsoft Teams meeting -- needs
    everyone's consent, mirroring the README's existing `[!WARNING]` callout but where it
    can't be missed mid-session). Verified for real: `--mode call` with a real `ffmpeg`
    on `PATH` (this tool session's own PATH lacks it; temporarily prepended the real
    winget-installed `ffmpeg.exe` directory to confirm) rendered the bordered red panel
    correctly between the environment-check table and "Recording to: ...", and real
    `ffmpeg`/the recording file it produced were both cleaned up (process killed, WAV
    deleted) right after -- the run itself is otherwise untested beyond that, since
    `AnsiConsole.Live`'s cursor handling still can't run in this piped, non-interactive
    tool session (`System.IO.IOException: The handle is invalid` from
    `LegacyConsoleCursor.Show`, unrelated to this change -- the same class of limitation
    as the `SelectionPrompt` menu itself, see above). Not verified: how the panel reads
    and wraps in a real interactive terminal window, same caveat as items 5 and 15.
17. **The installed app crashed immediately with `Could not find 'VoiceLocalCli.slnx'`**
    (found live installing the real v0.1.0 `Setup.exe`) -- see
    `docs/adr/0005-installed-app-bootstraps-the-engine.md` for the full design. Verified
    for real, twice:
    - A throwaway copy of the built exe + a bundled `engine`/`scripts`/`Assets` folder
      (simulating what `release.yml` now produces, in a plain folder with no `.slnx`
      anywhere above it) correctly resolved the engine to the bundled folder next to the
      exe instead of crashing.
    - The actual v0.1.0 install already on this machine
      (`%LOCALAPPDATA%\VoiceLocalCli\current\`), with its binaries and the same bundled
      folders updated in place: correctly detected `IsInstalled = true`, resolved the
      Python venv to the new stable `%LOCALAPPDATA%\voice-local-cli\engine\.venv\`
      location (not the bundled, update-managed folder), correctly showed "missing" for
      both the venv and ffmpeg, and reached the "run setup now?" bootstrap offer.

    Not verified: actually confirming that prompt and watching the bundled `Setup.ps1`
    run end to end (`AnsiConsole.Confirm` fails with "Failed to read input in
    non-interactive mode" in this piped tool session -- the same class of limitation as
    the `SelectionPrompt` menu, see above, needs a human at a real keyboard); the
    "Repair engine setup" Settings item; "Create desktop shortcuts"' installed-mode
    branch (`VelopackLocator.Current`-based target) actually producing a shortcut that
    launches the installed exe and runs a mode; and the real `release.yml` bundling step
    itself, which was only reproduced locally with the same `Copy-Item` commands, not
    run on a hosted `windows-latest` runner yet -- needs a real `vX.Y.Z` tag push.
18. **The real bootstrap confirmation (item 17's main gap) is now confirmed, twice, by
    Frank at a real keyboard (2026-10-10).** First machine: confirmed, `Setup.ps1` ran
    end to end, installed the venv and all packages for real, the app then showed
    `Python engine OK (bootstrapped for v0.1.0)` and no more bootstrap offer -- also
    directly confirmed the resulting venv's `pip list` has `torch`/`transformers`/
    `faster_whisper`/`pyannote.audio` actually installed, and ffmpeg resolving correctly
    once a fresh shell's PATH picked up the winget install. Second machine: confirmed a
    real, previously-unknown bug instead -- `Setup.ps1`'s "Python" step only checked that
    *some* `py`/`python` command was on PATH, not that Python 3.14 specifically was
    registered with the `py` launcher (step 3 hardcodes `py -3.14`). This second machine
    had Python 3.10 pre-installed for something else, so the check passed, 3.14 was
    never installed, and `py -3.14 -m venv $venvDir` then failed with "Requested Python
    version (3.14) not installed" -- compounded by a second bug: the venv-creation step
    didn't check whether that command actually succeeded before printing `[ok] venv
    created` and moving on, so the real error only surfaced several steps later as a
    confusing `CommandNotFoundException` from `pip` trying to call a `python.exe` that
    was never created. Both fixed: the Python step now checks `py -3.14 --version`
    specifically, and venv creation checks `$LASTEXITCODE`/`Test-Path` before declaring
    success. **Update (same day, v0.1.2):** the second machine was re-run with the fix
    and confirmed it -- ffmpeg already present, Python 3.14 correctly detected as
    missing and installed via winget for real (a genuinely fresh install, not a
    simulated one: real winget download/hash-verify/install output), venv created
    successfully. This also confirms the "install Python 3.14 via winget" path noted as
    unverified above.
19. **The pip-install step looked hung, twice, on two different real machines
    (2026-10-10) -- not a bug, but a real UX problem.** `pip install -e "$engineDir"
    --quiet` pulls in `torch`/`transformers`/`pyannote.audio` with zero visible output
    for several minutes; both times it was reported as "nothing happens, can't go back,
    ESC does nothing" (ESC genuinely does nothing here by design -- the bootstrap runs
    `Process.WaitForExit()` synchronously, before the per-session `ConsoleEscapeWatcher`
    is ever wired up; that's a session concept, not a setup-script one). The second time,
    it was closed mid-install after a few minutes of waiting. Confirmed not harmful:
    `Setup.ps1`'s pip install runs unconditionally after the venv exists/was-just-created
    check, so simply running the bootstrap again resumes/completes it -- pip skips
    already-installed packages. Fixed by dropping `--quiet` from the main pip install (pip's
    own `Collecting`/`Downloading`/`Installing` output is the real fix, not a bespoke
    progress bar) plus an explicit "this can take several minutes" notice before it
    starts. **Follow-up, same day:** reported live that the *next* step, "Optional GPU
    acceleration," now looked hung the same way once the main install stopped being
    silent -- it was still fully suppressed (`--quiet 2>&1 | Out-Null`), its own real
    `pip install` of `optimum-intel[openvino]`/`openvino-genai`. Fixed the same way (no
    `--quiet`, no output redirection, plus a heads-up line that failing here is expected/
    fine), and also dropped `--quiet` from the small `pip install --upgrade pip` call
    just above for the same consistency reason -- every step that can meaningfully take
    more than a couple seconds now shows pip's own real progress rather than nothing.
    Not yet verified: that the real, now-visible pip output actually reads as reassuring
    rather than alarming in a real terminal -- needs a human to watch a real run, same as
    every other visual/UX judgment call in this app.
20. **NVIDIA GPU acceleration via CUDA (`_cuda_backend.py`, 2026-10-10)** -- see
    `docs/adr/0006-nvidia-cuda-as-a-second-gpu-backend.md` for the full design (why CUDA's
    own availability can only be confirmed by actually attempting to load a model, the
    CUDA → OpenVINO → CPU priority, the new `--backend cuda` value). Verified: `pytest
    --cov` (131 tests, 87.99% engine coverage, `_cuda_backend.py` itself 100%),
    `ruff check`/`ruff format --check` clean (both run from `src/engine`, matching CI's
    `working-directory`). **No NVIDIA GPU exists on the machine this was built on** -- the
    detection/fallback logic is confirmed only against mocks (no real GPU present means
    `_cuda_backend.try_load_model()`'s real try/except path was also exercised for real,
    just always hitting the "no GPU" branch, same as `_openvino_backend.is_available()`
    always did on this machine before an Intel GPU was ever involved). Needs a human on
    actual NVIDIA hardware to confirm: the cuBLAS/cuDNN prerequisite actually works once
    installed by hand per the new README section, `--backend auto` actually prefers CUDA
    over CPU and produces correct transcriptions, and whether `compute_type="float16"` is
    the right default across different NVIDIA GPU generations (older cards may need
    `int8_float16` instead -- not yet tested either way).
21. **Dictate stuck on "Starting..." with no feedback, reported live (2026-10-14) on this
    project's own dev machine (Intel-only, no NVIDIA GPU) running the real installed
    `v0.1.5` copy.** Investigated directly against that exact installed venv/bundled
    engine/configured mic device: `_cuda_backend.try_load_model()` fails fast (~1-2s, no
    hang), the full `auto` backend chain (CUDA attempt -> OpenVINO fallback) completes in
    ~5s, and a full `dictate.py` run against a real, separately-launched ffmpeg capture of
    the configured mic reaches `@@STATE:{"name": "listening"}` within a few seconds too --
    none of it reproduced an actual hang. What's real and fixed regardless: `DictationSession`/
    `LiveTranscriptSession` only ever listened to the engine's stdout
    (`OutputLineReceived`) for phase changes, never its stderr
    (`ErrorLineReceived`, where `_console.py`'s `info()`/`ok()`/`warn()` go) -- so
    whatever the engine is doing before its first `@@STATE:` event (loading a backend,
    waiting on ffmpeg's first segment) was always a silently ticking clock, indistinguishable
    from a real hang. Fixed by surfacing those stderr lines (ANSI codes stripped, see
    `EngineStatusLineFormatter`) as a second header line in both the Dictate and Live TUIs.
    Not yet confirmed: whether Frank's original report was this exact gap (plausible --
    his machine may simply be slower than this one at the same steps) or something else
    entirely that happened not to reproduce here; needs watching a real run on his machine
    with the fix in place.
22. **Call-mode transcription had a hard 20-minute cap and swallowed the engine's stderr,
    reported live (2026-10-21) on a real >1h call: it showed only the status spinner, then
    "Transcription did not finish in time or failed" with no transcript.** Two real problems,
    both fixed here. First, `CallRecordingSession` killed `transcribe.py` after a fixed
    `TranscriptionTimeout` of 20 minutes; a long call's transcription (Whisper plus, with an
    `HF_TOKEN` set, pyannote diarization on CPU) legitimately runs far longer the longer the
    call was, so the cap killed the pass mid-run and discarded the result before the
    `finished` event was ever emitted. The cap is removed entirely: Call is a batch job that
    now runs to completion (`ChildProcessStopSequence.WaitUntilExitOrKillOnCancelAsync`),
    with the user's window-close/hard-kill (`ConsoleCtrlHandler` + the Job Object) still the
    way it ends early. Second, same gap as item 21 but for the one TUI that item never
    touched: Call subscribed only to the engine's stdout (`OutputLineReceived`), never its
    stderr, so the long transcription/diarization pass was a silent spinner and a real crash
    (the "or failed" half of the old message) was invisible. Call now surfaces the engine's
    stderr prose live (`EngineStatusReceived`, ANSI stripped via `EngineStatusLineFormatter`,
    same as Dictate/Live), and the final message no longer claims a timeout. Verified this
    session: `dotnet build`/`dotnet test` (94 tests, 97%+ line coverage on the hexagonal
    core), `dotnet format --verify-no-changes` clean. **Not verified: an actual long call.**
    Needs a human to run Call mode against a real recording of 20+ minutes (ideally the 1h+
    one that triggered this, still on disk) and confirm it transcribes all the way to the
    `.txt` instead of being cut off, and that the spinner shows the engine's own progress
    lines (e.g. "Running speaker diarization ...") during the pass rather than a frozen
    label.
23. **"Re-transcribe a recording" menu option (new), the recovery path for item 22's two
    orphaned WAVs (`call_2026-10-21_*.wav`, recorded on the old `v0.1.5` binary that still
    had the 20-minute cap, both left without a `.txt`).** Adds a top-level menu action that
    lists the `*.wav` files in the recordings folder (newest first, each annotated with its
    size and whether a transcript already exists) and runs `transcribe.py` against the chosen
    one with no recording step -- `CallRecordingSession.TranscribeExistingAsync`, reusing the
    same engine launch, event wiring, and no-timeout wait as a normal Call. Verified this
    session: `dotnet build` and `dotnet test` (100 tests, 97.59% line coverage on the
    hexagonal core) both clean, `dotnet format --verify-no-changes` clean. The six new
    `TranscribeExisting*` tests cover the Application-layer behaviour (launches only the
    engine and nothing else, passes the given file, sets `HF_TOKEN`, returns null on a
    no-`finished` exit, surfaces stderr, rejects a blank path). **Not verified end to end:**
    picking a real recording in the running app and watching it transcribe to a `.txt` --
    the recordings-folder listing, the overwrite note when a `.txt` already exists, the
    no-token "without speaker diarization" path, and the empty-folder message are all UI
    (`Program.cs`, the composition root, excluded from coverage by design) and need a human
    on a real install. The natural first run is recovering the two `call_2026-10-21_*.wav`
    files above.

24. **OpenVINO Live/Call startup failed with "Empty weights data in bin file or bin file
    cannot be found!" on this machine (2026-10-22), stuck on "Starting..." instead of
    transcribing.** The ~800 MB GPU model is downloaded on first use, not bundled. The v0.1.8
    update (Velopack replaces the whole install folder) wiped the previously downloaded copy,
    and the fresh download was interrupted after the small tokenizer `.bin` but before the
    172/645 MB `encoder`/`decoder` weights. `ensure_model` only checked for *any* `.bin`, so it
    treated the half-download as complete; `load_pipeline` had no fallback, so the engine
    crashed instead of using CPU. Fixed three ways: (a) in an installed copy the model now
    lives at `%LOCALAPPDATA%\voice-local-cli\engine\ov-models` (beside the venv, outside the
    Velopack-managed folder), so an update no longer wipes it and forces a re-download --
    mirrors `RepositoryLayout.EngineVenvRoot`; a dev checkout keeps it in `src/engine/ov-models`
    unchanged. (b) `ensure_model` now requires both actual weight files, each above a 1 MB
    floor, and re-downloads the missing ones when they aren't there, so an interrupted attempt
    repairs itself instead of staying broken forever. (c) `load_backend` (Live/Dictate) and
    `transcribe.py`'s main (Call) catch a load failure and fall back to CPU with a warning,
    honoring the docstring's promise. Covered by engine tests (`_resolve_model_dir` dev/installed
    split, `_model_is_complete`, the re-download and incomplete-download paths, both
    CPU-fallback paths); 142 tests, 88% coverage, `ruff check`/`ruff format` clean. **Not
    verifiable by CI:** the real Intel-GPU path can't run on a hosted runner. The immediate
    unblock on this machine was copying the two missing weight files into the v0.1.8 install by
    hand; the stable-location move still needs a human on a real GPU run after updating to the
    fixed build -- confirm Live/Call loads the GPU pipeline and reaches "recording", and that a
    later app update no longer triggers a re-download.

25. **CUDA transcription crashed mid-run with "Library cublas64_12.dll is not found or cannot
    be loaded" on a real NVIDIA machine (2026-12-02), the first ever to exercise the CUDA path
    (item 20's open prerequisite).** An NVIDIA GPU with a driver is enough for
    `_cuda_backend.try_load_model` to *construct* the faster-whisper model, so detection passed
    -- but the cuBLAS/cuDNN CUDA-12 runtime libraries weren't installed, and that only surfaces
    when a matmul actually runs, i.e. during the first real transcription. The CUDA path had no
    fallback (unlike the OpenVINO path), so the session crashed instead of degrading. Fixed by
    running a one-second warm-up inference inside `try_load_model` (no `vad_filter`, so the
    encoder actually executes): a missing/mismatched cuBLAS or cuDNN now fails during the
    availability check, which returns None and lets `auto` fall back to OpenVINO/CPU cleanly.
    Covered by engine tests (warm-up is invoked and consumed on success; a warm-up that raises
    returns None and warns -- the regression case). **Not verifiable by CI:** no hosted runner
    has an NVIDIA GPU. Two things still need a human on a real NVIDIA machine: with cuBLAS/cuDNN
    installed, that `--backend auto` actually accelerates on CUDA; and without them, that the
    warm-up now triggers the clean fallback instead of the mid-transcription crash.

26. **Dictation now types text as Unicode keystrokes, not via pyautogui (`_keystrokes.py`,
    2026-12-09), the fix for dropped umlauts and special characters.** Reported live: dictated
    German came out with every ä/ö/ü/ß and most punctuation missing ("Sätze" -> "Stze", "für"
    -> "fr"). The cause was never recognition -- the `*.dictate.txt` log always held the correct
    umlauts (Whisper gets them right, the file is UTF-8) -- it was `pyautogui.write()`, which
    maps characters through a table fixed to a US keyboard and silently drops everything not on
    it. Replaced with `_keystrokes.type_text()`, injecting each character by its Unicode code point
    via `SendInput`/`KEYEVENTF_UNICODE` (layout-independent, no clipboard touched). Unit tests
    lock down the thing that made an earlier SendInput attempt inject nothing in a terminal
    (2026-10-09): `cbSize == sizeof(INPUT)`, a keydown *and* keyup per code unit, and surrogate
    pairs for non-BMP characters; a short/zero injection now raises and dictate.py warns instead
    of crashing. **Not verifiable by CI:** no hosted runner has a focusable desktop to type into.
    Needs a human on the real machine: dictate a German sentence with umlauts and punctuation
    and confirm it arrives intact **in the actual target windows Frank uses** -- a normal editor
    or chat box, Teams, and crucially a terminal / wmux pane, since that is exactly where the
    2026-10-09 SendInput attempt failed. If any one window stays blank, `--type-method pyautogui`
    is the documented fallback (umlauts lost again, but never worse than before), and that is the
    signal to revisit (pynput is the known-good plan B).

27. **Live/Dictate recognition quality was improved (2026-12-09): larger CUDA model, a German
    orthography primer, cross-pause context, and a higher default pause threshold.** Same report
    as item 26: punctuation sparse, sentences cut off, and a short pause mid-thought read as two
    broken, capitalized fragments. Four changes, none catchable by CI (they need ears on real
    audio, and no runner has an NVIDIA/Intel GPU): (a) the CUDA Live/Dictate path now loads
    `large-v3-turbo` instead of `small` (CPU stays on `small` for speed; OpenVINO already used
    the large model) -- so once cuBLAS/cuDNN are in (item 25), dictation gets the better model,
    not just more speed; (b) a German `initial_prompt` primer biases casing/punctuation/umlauts;
    (c) a short rolling tail of the transcript is carried into the next chunk's prompt so a
    sentence split across a pause keeps its context; (d) `--pause-seconds` default raised 0.6 ->
    1.0 so brief thinking pauses no longer cut a sentence. Needs a human: dictate a few
    multi-sentence passages with natural pauses and confirm the text reads as flowing sentences
    with sensible punctuation, not choppy fragments, and that the added end-of-utterance latency
    still feels "live enough". Tuning knobs if not: lower `--pause-seconds` (snappier, choppier)
    or raise it; watch for the model *repeating* the carried-over context (the known risk of
    prompt-threading) -- if that appears, `CONTEXT_TAIL_CHARS` in `transcribe_live.py` is the
    dial, 0 disables it.

28. **Dictation over Remote Desktop: hang fix and a focus-guard override (`_window.py`,
    `--focus-guard`, 2026-12-09).** Reported live: dictating while working over RDP (from one
    machine into another) would freeze the window detection and then stop working on the host
    until a restart. Both symptoms come from the Windows session/desktop model, not a logic bug:
    the title lookup (`GetWindowText`) is synchronous and stalls on an unresponsive foreground
    during an RDP connect/disconnect, and a disconnected RDP session has no input desktop, so
    `SendInput` and `GetForegroundWindow` have no target. Mitigations shipped: `active_window_title()`
    now detects an RDP context (`_window.in_rdp_context()` -- either the engine's own session is
    remote via `SM_REMOTESESSION`, or the focused window is the mstsc client) and returns a
    constant `"(RDP)"` placeholder *without* the blocking title query, which both removes the
    stall and lets the focus guard pass (before == after). A new `--focus-guard {on,off}` flag
    (Domain `DictationSettings.FocusGuard`, persisted as `OrchestratorSettings.DictationFocusGuard`,
    Settings menu entry "Dictation typing over Remote Desktop (RDP)") is the manual override:
    `off` always types, for an RDP setup the auto-detection doesn't recognize. Covered by engine
    tests (RDP detection by both signals; the `"(RDP)"` placeholder; guard off types through a
    focus change; guard on relaxes under RDP) and a .NET test (the flag reaches dictate.py's args).
    **Not verifiable by CI** (no RDP session, no focusable desktop) and a hard OS limit remains
    no software can lift: typing into a *disconnected* (not just connected) RDP session is
    impossible. Needs a human: dictate inside a connected RDP session, both with the tool running
    *inside* the remote session and with it running locally while typing into the mstsc window,
    and confirm it neither hangs nor silently drops to log-only; then flip the Settings toggle to
    "off" and confirm it still types when the automatic detection is bypassed.

29. **Keystrokes are paced over RDP so the burst isn't dropped/reordered (`_keystrokes.py`
    per-key delay, `--rdp-type-delay`, 2026-12-09).** Follows item 28's real-RDP test: with the
    engine on the local PC typing *through* mstsc, recognition was clean (the log) but the typed
    text was corrupted -- lost word-starts ("icht" for "nicht", "Wit" for "Wie"), fragments, and
    duplicated phrases. Cause: `_type_with_sendinput` injected the whole chunk as one zero-delay
    SendInput batch, which is atomic locally but gets dropped and reordered as mstsc forwards each
    KEYEVENTF_UNICODE event over the RDP channel. Fix: when the window label is "(RDP)", type one
    character's events per call with a short sleep between (`--rdp-type-delay`, default 10 ms;
    Domain `DictationSettings.RdpTypeDelaySeconds`, persisted as
    `OrchestratorSettings.DictationRdpTypeDelaySeconds`, Settings menu "Dictation typing speed over
    RDP" with 0/10/20/30 ms presets). Local typing keeps the fast single-batch path. Covered by
    engine tests (paced = one SendInput call per character with a sleep; zero delay = one batch;
    the delay is passed only for an "(RDP)" window) and a .NET test (invariant decimal point, so a
    German locale can't emit "0,02"). **Not verifiable by CI.** Needs a human on a real RDP link:
    dictate a few multi-sentence passages into the RDP session and confirm the typed text now
    matches the log without lost or duplicated characters; if the connection is slow and characters
    still drop, raise the Settings speed to 20 or 30 ms (or `--rdp-type-delay` higher) and re-check.
    Note this only helps the type-*through*-mstsc setup; running the engine inside the session
    (item 28) types locally and doesn't need pacing at all.
