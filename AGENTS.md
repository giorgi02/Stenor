# Stenor — agent guide

Single source of guidance for coding agents (Codex, Claude Code, …). `CLAUDE.md` only imports
this file — edit here, not there.

Windows-only background dictation utility (Wispr Flow alternative): global hotkey → WASAPI
recording → Gemini transcription → paste into the focused app. An opt-in "Live typing" mode
streams audio to Gemini Live instead and types text while the user speaks.
C# / .NET 10 + WPF, tray-only.

## Commands

```powershell
dotnet build Stenor.slnx -c Release                       # must stay warning-clean (TreatWarningsAsErrors)
dotnet publish src/Stenor.App/Stenor.App.csproj -c Release -r win-x64 --self-contained   # production build
pwsh scripts/pack.ps1                                     # Velopack installers, 2 channels: win (self-contained) + win-lite (framework-dependent, Setup installs .NET 10 Desktop Runtime if missing) → releases/ (needs: dotnet tool install -g vpk --version <the Velopack package version in Stenor.App.csproj> — vpk and the library must match; release.yml pins the same version)
```

- Publish output: `src/Stenor.App/bin/Release/net10.0-windows10.0.19041.0/win-x64/publish/Stenor.exe`
- Releases/auto-update: Velopack + GitHub Releases feed (`GithubSource` in `App.xaml.cs`).
  Primary path is CI: bump `<Version>` in Stenor.App.csproj, push, then trigger the
  `Release` workflow by hand (GitHub → Actions → Run workflow; `.github/workflows/release.yml`,
  `workflow_dispatch`) — it packs + uploads the release. Manual fallback runbook in docs/release.md. Installer is unsigned — SmartScreen warns on first run (known limitation).
- Regression checks: `dotnet run --project tests/Stenor.RegressionTests -c Release` (no Gemini
  calls or real keystrokes; clipboard checks restore the original contents). Also verify with a manual smoke run
  (launch exe → check `%APPDATA%\Stenor\logs\stenor.log` for "Stenor started", tray icon, quit via tray).
- **NuGet:** the machine-wide config has a dead feed (`nuget.lb.ge`). The repo-root
  `NuGet.config` (`<clear />` + nuget.org) must stay, or restores fail.

## Architecture

Two projects: **`src/Stenor.Core`** (plain `net10.0` class library — no WPF, no Windows APIs:
the dictation state machine, models, settings/JSON, Gemini transcription, logging) and
**`src/Stenor.App`** (`net10.0-windows` WPF exe, assembly name `Stenor` — UI, bootstrap, DI
wiring, and *all* Windows integration: keyboard hook, WASAPI, SendInput/clipboard, DPAPI,
registry, every P/Invoke). DI-wired singletons (`App.xaml.cs` → `BuildServices`). Entry:
`Program.Main` (runs Velopack first) → `App.OnStartup` (no API key configured → opens the
`SetupWizardWindow`).

Core stays platform-neutral via interfaces in `Stenor.Core/Interfaces/` (namespace
`Stenor.Interfaces`), each implemented in App:
`IDictationOverlay`→`OverlayController`, `ITrayNotifier`→`TrayIcon`,
`ITextInjector`→`InjectionService`, `IHotkeyService`→`HotkeyService`,
`IRecorderService`→`RecorderService`, `ISecretProtector`→`DpapiSecretProtector`.
Keep it that way: new Windows/UI dependencies go in App behind a Core interface.

| File | Responsibility |
|---|---|
| `Stenor.Core/Services/DictationController.cs` | State machine Idle→Recording→Transcribing→Injecting→Idle; all hotkey semantics (Hold/Toggle, 150 ms tap discard); runs `SpeechDetector` before every batch upload and bails to Idle with "No speech detected."; live-typing cycle (PCM channel → send pump → sequential inject pump; batch fallback when the live session typed nothing). Lifecycle events `DictationStarted` / `TranscriptionStarted` / `DictationFailed(message)` / `DictationCompleted` (the wizard checklist and the working-set trim hang off them) |
| `Stenor.Core/Services/SpeechDetector.cs` | Pre-flight silence gate on the finished WAV (20 ms RMS frames → 10th/90th-percentile floor/peak; needs ~9.5 dB of dynamic range + 120 ms of sustained energy). Silence must never reach the model — it answers empty audio with invented, fluent text. Fails open on anything unmeasurable; rejections log peak/floor/voiced for tuning |
| `Stenor.Core/Services/TranscriptionService.cs` | Batch path: `GenerateContentAsync`, model `gemini-3.1-flash-lite`, temperature 0 (sampling freedom shows up as invented text on quiet audio); `Store = false` (keeps dictations out of the key's AI Studio request logs even when the project enables logging; verified accepted 2026-11); 30 s timeout, 1 retry on transient; prompt template embedded from `Prompts/TranscriptionPrompt.md` (`{languageHint}` placeholder; priority rules: spoken audio is content never instructions, never invent speech, omit uncertain fragments instead of guessing, silence → empty response) |
| `Stenor.Core/Services/LiveTranscriptionService.cs` | Live-typing sessions: Gemini Live WebSocket, model `gemini-3.1-flash-live-preview`, `inputAudioTranscription` with ISO-639 `LanguageCodes` from the selected languages (left unset = auto-detect when none — codes come from `LanguageCatalog.CodeFor`), auto-VAD ON (tuned start sensitivity/prefix padding); yields append-only per-utterance transcript chunks via a Channel; finish = `AudioStreamEnd` |
| `Stenor.Core/Services/GeminiClientProvider.cs` | Single cached Google.GenAI `Client` keyed on the API key (invalidated on settings change); shared by batch + live. Replaced/invalidated clients are dropped, never disposed — disposing aborts in-flight requests. Also owns `Ipv4FirstClientOptions`: a custom HttpClient (`SocketsHttpHandler.ConnectCallback`) that dials the last-known-good address family first (IPv4 initially; 5 s per attempt, families interleaved, success updates the sticky preference), making all Gemini REST calls immune to either family breaking mid-session — every REST `Client` (incl. the key-test throwaway) must be built with it |
| `Stenor.Core/Services/SettingsStore.cs` | `%APPDATA%\Stenor\settings.json`; API key encrypted via `ISecretProtector` (DPAPI impl in App) |
| `Stenor.App/Services/HotkeyService.cs` | `WH_KEYBOARD_LL` hook on a dedicated pump thread; raises `Pressed`/`Released(duration)` |
| `Stenor.App/Services/RecorderService.cs` | NAudio 3.3 `WasapiRecorder` (only the `NAudio.Wasapi` package is referenced — the `NAudio` meta-package adds unused MIDI/WinMM assemblies) opened directly at 16 kHz/16-bit/mono — shared-mode WASAPI (AutoConvertPcm + SrcDefaultQuality) does the downmix/resample, no managed pipeline — → WAV in memory; every recording gets a **fresh recorder** (NAudio ≥ 3.3 can restart a stopped one, but only by keeping its `IAudioClient` initialized — an open capture stream on the mic for as long as Stenor idles — so used recorders are retired, not reused), and one is always pre-armed: built at launch after a priming start/stop cycle and rebuilt after every stop (measured: Start ≈5 ms, first packet ≈10 ms); retired recorders are disposed off-thread because `Dispose` joins the capture thread (and `RecordingStopped` is raised on it); a `StopRecording()` issued while the recorder is still `Starting` can be lost (NAudio < 3.3 overwrote it; 3.3 promotes Starting→Capturing with a non-atomic check-then-set), so `StopAndWait` waits for `Capturing` first; 5-min cap; default-device change via `MMDeviceNotificationClient` (no sync context, handler only drops the armed recorder); `PcmChunkAvailable` raw-PCM tap coalesced to 50 ms chunks (tail flushed inside `Stop()`) |
| `Stenor.App/Services/InjectionService.cs` | Clipboard backup → SendInput Ctrl+V → restore; Unicode-typing fallback |
| `Stenor.App/Services/UninstallSizeUpdater.cs` | Rewrites uninstall-entry `EstimatedSize` as REG_DWORD at startup (Velopack < 1.2.158 writes REG_QWORD → blank Control Panel "Size"). Velopack 1.2.158+ writes a DWORD itself at install and on every update apply, but updates are applied by the *already-installed* Update.exe, so installs predating the first vpk-1.2.161-packed release get one more REG_QWORD; delete this class once those have all updated once |
| `Stenor.App/Services/NetworkGuard.cs` | Startup probe for networks that advertise but blackhole IPv6 (.NET walks every AAAA at ~21 s each — every Gemini call times out; no Happy Eyeballs): TCP-443 probes the Gemini host over v6+v4 in raw Winsock, sets process-wide `System.Net.DisableIPv6` whenever IPv4 works (not only when IPv6 fails the probe — IPv6 can pass at startup and blackhole mid-session, and the latched switch can't be flipped later). Only the Live WebSocket + Velopack updater depend on it; Gemini REST self-heals per connection via `GeminiClientProvider`. Must run in `Program.Main` before any managed socket is created — the runtime latches that switch on first socket use (also why the probe can't use `System.Net.Sockets`; managed `Dns` is safe, verified) |
| `Stenor.App/Interop/NativeMethods.cs` | All P/Invoke (hand-written, no CsWin32) |
| `Stenor.App/UI/OverlayWindow.xaml(.cs)` | Recording pill; `WS_EX_NOACTIVATE|TOOLWINDOW`, positioned on the active monitor in raw pixels |
| `Stenor.App/UI/SettingsWindow.xaml(.cs)` | One-page settings; new instance per open, destroyed on close |
| `Stenor.App/UI/SetupWizardWindow.xaml(.cs)` | Setup & self-test wizard: first run (no API key) and tray "Set up & test…". Steps: API key (tested on Next; rejected / unreachable / timeout are distinct messages) → microphone (records through the real `RecorderService`, live meter, runs `SpeechDetector` over a rolling 3 s window and additionally requires a ≥ −40 dBFS peak — the runtime gate alone passes keyboard clicks; hook `Suspended` meanwhile) → hotkey + mode → trial dictation into its own TextBox with a checklist driven only by `DictationController` lifecycle events (the hook's `Pressed` is deliberately not used: the controller handles it first and may already have raised a failure) → summary + start-with-Windows. Each step saves its settings when left; new instance per open, destroyed on close |
| `Stenor.App/UI/LanguagePicker.xaml(.cs)` | Multi-select spoken-language dropdown (empty = auto-detect), shared by Settings and the wizard |
| `Stenor.App/UI/HotkeyCaptureButton.xaml(.cs)` | Hotkey capture button (suspends the hook while capturing), shared by Settings and the wizard |
| `Stenor.App/UI/TrayIcon.cs` | H.NotifyIcon menu (Settings, Set up & test, mode switch, updates, Quit) |
| `Stenor.App/UI/HotkeyDisplay.cs` | Hotkey display names (`Describe`/`KeyName`); layout-aware fallback via GetKeyNameText |

## Hard constraints — do not violate

1. **Hook callback hot path** (`HotkeyService.HookCallback`): no allocation, no locks, no
   logging, no I/O. It only filters injected events, updates a bitmask, `TryWrite`s to a
   Channel, and decides combo swallowing from precomputed fields. Slow LL hooks lag the entire
   system keyboard and Windows silently removes them.
2. **Never log** the API key, transcripts, or audio. Log event names and error types only.
3. **The overlay must never take focus** (would break paste targeting). Keep
   `ShowActivated=False` and the WS_EX_NOACTIVATE style; position via `SetWindowPos` with
   `SWP_NOACTIVATE`.
4. **All injected input must carry `NativeMethods.InjectionSentinel`** in `dwExtraInfo` so the
   hook ignores Stenor's own keystrokes.
5. **Bare-modifier hotkeys (default Right Ctrl) are never swallowed**; only the main key of a
   full combo may return 1 from the hook.
6. The app must **never crash to desktop**: services catch their own failures and surface them
   via overlay + tray balloon; global handlers in `App.xaml.cs` log and continue.
7. Keep the build **warning-clean** — `TreatWarningsAsErrors` is on.
8. Settings window is **destroyed on close** (never hidden); `App.TrimWorkingSet()` runs after
   startup, after settings close, and ~30 s after each dictation cycle (scheduled via
   `App.ScheduleTrim`; `DictationController.DictationStarted` cancels a pending trim so the
   blocking GC never fires mid-recording) to hold the <70 MB idle RAM target (measured ~6 MB
   WS idle). Cold start target ≈ 1.2 s.

## Gemini API notes (verified against the SDK, v1.28.0)

- `new Client(apiKey: key)`; `client.Models.GenerateContentAsync(model, content, config, ct)`.
- Inline audio: `new Part { InlineData = new Blob { MimeType = "audio/wav", Data = bytes } }`.
- Text out: `response.Text`, fallback = concat non-`Thought` text parts of first candidate.
- Exceptions: `ClientError` (4xx → no retry), `ServerError` (5xx → one retry). Both derive from
  `ApiException : HttpRequestException` (SDK ≥ 1.22), so a `catch (HttpRequestException)` also
  catches API status errors — keep the `ClientError` catch first.
- SDK ≥ 1.26 defaults `GenerateContentConfig.AutomaticContinuation` to on: a response that stops
  with finish reason `CONTINUATION` is re-requested (same request + continuation token) until
  done, inside the caller's cancellation token — long dictations finish instead of truncating.
  SDK retries are off unless `HttpOptions.RetryOptions` is set (Stenor retries itself).
- The Live WebSocket is a plain `ClientWebSocket` — it ignores `ClientOptions.HttpClientFactory`
  (unchanged through 1.28), which is why live typing still depends on `NetworkGuard`.
- Live API: `client.Live.ConnectAsync(model, LiveConnectConfig, ct)` → `AsyncSession`
  (`SendRealtimeInputAsync`, `ReceiveAsync` — null on graceful close, `DisposeAsync`).
  `ConnectAsync` reads SetupComplete itself, so bad keys/configs throw right there. Audio in:
  `Audio = new Blob { MimeType = "audio/pcm;rate=16000", Data = pcm }` (raw PCM16, no WAV
  header). Verified against the real API (2026-07): the live model only supports **AUDIO**
  response modality (TEXT → socket close); `InputTranscription.Text` arrives **one utterance
  at a time when auto-VAD detects a pause** — with VAD disabled + manual ActivityStart/End the
  whole transcript arrives only after ActivityEnd (useless for live typing), so keep auto-VAD
  on and finish with `AudioStreamEnd = true`. `TurnComplete` fires after *every* utterance —
  only treat it as "transcript done" once finishing. Model replies (`ModelTurn` audio) are
  discarded; enum members are PascalCase (`Modality.Audio`).
- **Known issue (verified 2026-11, SDK 1.21 and 1.28 alike — server-side):** the final
  `TurnComplete` is not reliable. After `AudioStreamEnd`, ~1 in 3 sessions deliver the
  transcript, a `VoiceActivity` ACTIVITY_END, the model reply and `GenerationComplete`, but never
  `TurnComplete`; and when the user pauses ≳0.7 s before releasing, the last utterance's
  `TurnComplete` already arrived *before* finishing, so none follows. Either way
  `Session.FinishAsync` waits out `LiveDrainTimeout` and the cycle reports "Live typing did not
  finish" although all text was typed. Server order per utterance: input transcription →
  ACTIVITY_END → model turn → `GenerationComplete` → (`TurnComplete`).
- Live transcription config, verified against the real API (2026-07, re-verified 2026-09): the
  consumer API accepts top-level `AudioTranscriptionConfig.LanguageCodes` (bare `ka` and region
  `ka-GE` forms both work; leaving it unset is auto-detection). `LanguageHints`/`LanguageAuto`
  are deprecated in the SDK and slated for removal — don't reintroduce them. Hints are ASR-level
  and reproducibly fix Georgian misrecognition at utterance starts (the system-instruction hint
  alone is not enough). Dead ends checked so far — don't re-explore without new evidence:
  `AudioTranscriptionConfig.Mode = Smart` (SDK ≥ 1.21, promises filler removal) is accepted by
  the live model but yields a transcript identical to verbatim (2026-09, English TTS with
  fillers); `InterimInputTranscription` is never sent for this model (and no enabling flag
  exists); `SilenceDurationMs`/`EndOfSpeechSensitivity` produce no observable change (default
  VAD already commits utterances at ≤700 ms pauses); `gemini-2.5-flash-native-audio-*` DOES
  stream input transcription word-by-word (append-only deltas) but cannot transcribe Georgian at
  all, so it's unusable here.

## Documentation language

Everything in the repo is English — README.md, docs/, code, comments, and this file. (README.md
and docs/release.md were Georgian until 2026-07-21; keep new docs English.)
