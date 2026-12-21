using System.IO;
using System.Threading.Channels;
using System.Windows;
using Google.GenAI.Types;
using Stenor.Interfaces;
using Stenor.Interop;
using Stenor.Models;
using Stenor.Services;

namespace Stenor.RegressionTests;

// Dependency-free regression runner. No Gemini calls, microphone capture, or real key injection.
internal static class Program
{
    private static int _passed;

    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                SpeechChecks();
                SettingsChecks();
                await LiveChecks();
                await ControllerChecks();
                await InjectionChecks();
                Console.WriteLine($"Passed {_passed} regression checks.");
                app.Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                app.Shutdown(1);
            }
        });
        return app.Run();
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS: {name}");
        _passed++;
    }

    private static async Task<T> Throws<T>(Func<Task> action, string name) where T : Exception
    {
        try { await action().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (T ex)
        {
            Check(true, name);
            return ex;
        }
        throw new InvalidOperationException(name);
    }

    private static void SpeechChecks()
    {
        Check(!SpeechDetector.Analyze(Wav(30, _ => 0)).HasSpeech, "digital silence rejected");
        Check(!SpeechDetector.Analyze(Wav(30, _ => .01)).HasSpeech, "steady noise rejected");
        Check(!SpeechDetector.Analyze(Wav(10, t => t is >= 4 and < 4.02 ? .1 : .002)).HasSpeech,
            "isolated click rejected");
        foreach (var (duration, start) in new[] { (3, 0d), (30, 0d), (30, 14d), (30, 28d), (300, 149d) })
        {
            var wav = Wav(duration, t => t >= start && t < start + 2
                ? .04 + .02 * Math.Sin((t - start) * 20) : .002);
            Check(SpeechDetector.Analyze(wav).HasSpeech, $"speech retained: {duration}s clip, offset {start}s");
        }
        Check(SpeechDetector.Analyze(Wav(10, t => t is >= .9 and < 1.1 ? .05 : .002)).HasSpeech,
            "short word crossing a window boundary retained");
    }

    private static void SettingsChecks()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            """{ "LiveTyping": true, "ActivationMode": "Toggle" }""")!;
        Check(legacy.LiveTyping && legacy.LiveModel == LiveModel.FlashLive, "settings without a live model keep the existing default");
        var json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { LiveModel = LiveModel.TranscribeLive });
        Check(json.Contains("\"LiveModel\":\"TranscribeLive\"")
            && System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!.LiveModel == LiveModel.TranscribeLive,
            "live model choice round-trips as a string");
        Check(new AppSettings { LiveModel = LiveModel.TranscribeLive }.Clone().LiveModel == LiveModel.TranscribeLive,
            "live model choice survives Clone");
        Check(LiveTranscriptionService.ModelIdFor(LiveModel.FlashLive) == "gemini-3.1-flash-live-preview"
            && LiveTranscriptionService.ModelIdFor(LiveModel.TranscribeLive) == "gemini-transcribe-live-1",
            "live model ids");
    }

    private static byte[] Wav(int seconds, Func<double, double> amplitude)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var samples = seconds * 16000;
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16000);
        writer.Write(32000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        for (var i = 0; i < samples; i++)
        {
            // Constant frame energy with a speech-like changing envelope.
            writer.Write((short)(32767 * amplitude(i / 16000d) * (i % 2 == 0 ? 1 : -1)));
        }
        return stream.ToArray();
    }

    /// <summary>Fake Live transport scripted with the server event orders measured against
    /// both real models (2026-12). Writing null simulates the server closing the socket.</summary>
    private sealed class FakeLive
    {
        public readonly Channel<LiveServerMessage?> Messages = Channel.CreateUnbounded<LiveServerMessage?>();
        public readonly TaskCompletionSource StreamEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnStreamEnd;
        public Exception? SendFailure;
        public readonly LiveTranscriptionService.Session Session;

        public FakeLive() => Session = new LiveTranscriptionService.Session(
            async ct =>
            {
                try { return await Messages.Reader.ReadAsync(ct); }
                catch (ChannelClosedException ex) when (ex.InnerException is { } inner) { throw inner; } // like a real transport
            },
            input =>
            {
                if (SendFailure is not null) return Task.FromException(SendFailure);
                if (input.AudioStreamEnd == true) { OnStreamEnd?.Invoke(); StreamEnded.TrySetResult(); }
                return Task.CompletedTask;
            },
            () => { Disposed.TrySetResult(); return ValueTask.CompletedTask; }, new Logger());

        public void Send(params LiveServerMessage?[] messages)
        {
            foreach (var message in messages) Messages.Writer.TryWrite(message);
        }

        public Task Finish(int timeoutMs = 3000, CancellationToken ct = default) =>
            Session.FinishAsync(TimeSpan.FromMilliseconds(timeoutMs), ct);

        /// <summary>Reads every finalized chunk until the transcript stream completes.</summary>
        public async Task<List<string>> Drain()
        {
            var chunks = new List<string>();
            await foreach (var chunk in Session.Transcripts.ReadAllAsync().WithCancellation(
                new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token)) chunks.Add(chunk);
            return chunks;
        }
    }

    private static LiveServerMessage Message(LiveServerContent content) => new() { ServerContent = content };
    private static LiveServerMessage Activity(VoiceActivityType type) => new() { VoiceActivity = new VoiceActivity { VoiceActivityType = type } };
    private static LiveServerMessage Start() => Activity(VoiceActivityType.ActivityStart);
    private static LiveServerMessage End() => Activity(VoiceActivityType.ActivityEnd);
    private static LiveServerMessage Final(string text) => Message(new LiveServerContent { InputTranscription = new Transcription { Text = text } });
    private static LiveServerMessage Interim(string text) => Message(new LiveServerContent { InterimInputTranscription = new Transcription { Text = text } });
    private static LiveServerMessage GenerationComplete() => Message(new LiveServerContent { GenerationComplete = true });
    private static LiveServerMessage TurnComplete() => Message(new LiveServerContent { TurnComplete = true });
    private static LiveServerMessage WaitingForInput() => Message(new LiveServerContent { WaitingForInput = true });

    /// <summary>One flash-live utterance as the server sends it (TurnComplete optional).</summary>
    private static LiveServerMessage[] FlashUtterance(string text, bool turnComplete = true) =>
        turnComplete ? [Start(), Final(text), End(), GenerationComplete(), TurnComplete()]
            : [Start(), Final(text), End(), GenerationComplete()];

    private static async Task<long> Timed(Func<Task> action)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await action().WaitAsync(TimeSpan.FromSeconds(10));
        return watch.ElapsedMilliseconds;
    }

    private static async Task LiveChecks()
    {
        var grace = (int)LiveTranscriptionService.Session.FinishGrace.TotalMilliseconds;

        // --- preserved: delivery before finish, tail after finish, explicit TurnComplete
        var live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start(), Final("synthetic prefix"), End(), TurnComplete());
            Check(await live.Session.Transcripts.ReadAsync() == "synthetic prefix", "live utterance delivered before finish");
            live.Send(Start());
            var finish = live.Finish();
            await live.StreamEnded.Task;
            live.Send(Message(new LiveServerContent
            {
                GenerationComplete = true,
                InputTranscription = new Transcription { Text = "synthetic tail", Finished = true },
            }));
            Check(await live.Session.Transcripts.ReadAsync() == "synthetic tail", "live tail retained");
            live.Send(TurnComplete());
            await finish.WaitAsync(TimeSpan.FromSeconds(5));
            Check(true, "explicit final turn completes normally");
        }

        // --- flash-live: release right after speech, final TurnComplete missing (known server issue)
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start());
            live.OnStreamEnd = () => live.Send(Final("synthetic one"), End(), GenerationComplete());
            var elapsed = await Timed(() => live.Finish());
            Check(elapsed < grace, "missing final TurnComplete does not wait out the drain timeout (or the grace)");
            Check(string.Join("|", await live.Drain()) == "synthetic one", "missing final TurnComplete keeps the last utterance");
        }

        // --- release after a pause: the last utterance was finalized before the release
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(FlashUtterance("synthetic one"));
            await live.Session.Transcripts.ReadAsync();
            var elapsed = await Timed(() => live.Finish());
            Check(elapsed >= grace - 50 && elapsed < grace + 1000, "release after a pause finishes after the grace, not the timeout");
            Check((await live.Drain()).Count == 0, "release after a pause adds nothing");
        }

        // --- flash-live: utterance closed by ACTIVITY_END + WaitingForInput only
        live = new FakeLive();
        await using (live.Session)
        {
            live.OnStreamEnd = () => live.Send(Start(), Final("synthetic word"), End(), WaitingForInput());
            await live.Finish();
            Check(string.Join("|", await live.Drain()) == "synthetic word", "speech starting at release is finalized without GenerationComplete");
        }

        // --- late start of speech: ACTIVITY_START arrives inside the grace, final after it
        live = new FakeLive();
        await using (live.Session)
        {
            live.OnStreamEnd = () => _ = Task.Run(async () =>
            {
                await Task.Delay(grace / 5);
                live.Send(Start());
                await Task.Delay(grace + 200); // final lands after the grace has elapsed
                live.Send(Final("synthetic late"), End());
            });
            await live.Finish();
            Check(string.Join("|", await live.Drain()) == "synthetic late", "late start of speech within the grace is waited for");
        }

        // --- transcribe-live: interim hypotheses are never forwarded; finals exactly once
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start(), Interim("synthetic"), Interim("synthetic"), Interim("synthetic one"),
                Final("synthetic one."), GenerationComplete(), End(),
                Start(), Interim(" synthetic"), Interim(" synthetic two"));
            live.OnStreamEnd = () => live.Send(Interim(" synthetic two."), Final(" synthetic two."), GenerationComplete(), End());
            await live.Finish();
            Check(string.Join("|", await live.Drain()) == "synthetic one.| synthetic two.",
                "transcribe-live: interims skipped, finals once, server spacing preserved");
        }

        // --- multiple utterances with duplicated completion events
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start(), Final("synthetic one"), End(), End(), GenerationComplete(), GenerationComplete(),
                TurnComplete(), TurnComplete(), Start(), Final("synthetic two"), End());
            // A stale model completion for the previous utterance must not close a new one.
            live.Send(Start(), GenerationComplete(), TurnComplete());
            var finish = live.Finish();
            await live.StreamEnded.Task;
            await Task.Delay(grace + 300);
            Check(!finish.IsCompleted, "generation/utterance completion does not end the session");
            live.Send(Final("synthetic three"), End(), End(), GenerationComplete());
            await finish.WaitAsync(TimeSpan.FromSeconds(5));
            Check(string.Join("|", await live.Drain()) == "synthetic one|synthetic two|synthetic three",
                "multiple utterances and duplicated events: every final exactly once, in order");
        }

        // --- silence: no speech activity at all
        live = new FakeLive();
        await using (live.Session)
        {
            await live.Finish();
            Check((await live.Drain()).Count == 0, "silence finishes cleanly with no text");
        }

        // --- timeouts: an utterance that never closes is a bounded failure
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start(), Final("synthetic partial"));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Throws<LiveTranscriptionService.LiveTranscriptionException>(() => live.Finish(1200),
                "live drain timeout is a failure");
            Check(watch.ElapsedMilliseconds is >= 1100 and < 2500, "drain timeout is bounded");
        }
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start(), Interim("synthetic interim"));
            await Throws<LiveTranscriptionService.LiveTranscriptionException>(() => live.Finish(800),
                "interim without a final times out");
            Check((await live.Drain()).Count == 0, "interim-only text is never forwarded");
        }

        // --- disconnects
        live = new FakeLive();
        await using (live.Session)
        {
            live.Messages.Writer.TryComplete(new IOException("synthetic receive failure"));
            await Throws<IOException>(async () =>
            {
                await foreach (var _ in live.Session.Transcripts.ReadAllAsync()) { }
            }, "receive error reaches transcript consumer");
            await Throws<IOException>(() => live.Finish(1000), "receive error also reaches finish");
        }
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send((LiveServerMessage?)null);
            await Throws<LiveTranscriptionService.LiveTranscriptionException>(() => live.Drain(),
                "premature socket close reaches transcript consumer");
            await Throws<LiveTranscriptionService.LiveTranscriptionException>(() => live.Finish(1000),
                "premature socket close is a failure");
        }
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start());
            live.OnStreamEnd = () => live.Send((LiveServerMessage?)null);
            await Throws<LiveTranscriptionService.LiveTranscriptionException>(() => live.Finish(),
                "socket close with an utterance open is a failure");
        }
        live = new FakeLive();
        await using (live.Session)
        {
            live.OnStreamEnd = () => live.Send(Start(), Final("synthetic last"), End(), null);
            await live.Finish();
            Check(string.Join("|", await live.Drain()) == "synthetic last", "socket close after the final utterance is a normal end");
        }
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start(), new LiveServerMessage { GoAway = new LiveServerGoAway() });
            await Throws<LiveTranscriptionService.LiveTranscriptionException>(() => live.Finish(1000),
                "GoAway is a failure");
        }
        live = new FakeLive { SendFailure = new IOException("synthetic send failure") };
        await using (live.Session)
        {
            await Throws<IOException>(() => live.Finish(1000), "AudioStreamEnd send failure is preserved");
        }

        // --- cancellation
        live = new FakeLive();
        await using (live.Session)
        {
            using var cts = new CancellationTokenSource();
            var finish = live.Finish(3000, cts.Token);
            cts.Cancel();
            await Throws<OperationCanceledException>(() => finish, "user cancellation remains cancellation");
        }
        live = new FakeLive();
        await using (live.Session)
        {
            live.Send(Start());
            using var cts = new CancellationTokenSource();
            var finish = live.Finish(3000, cts.Token);
            await Task.Delay(grace + 200);
            cts.Cancel();
            await Throws<OperationCanceledException>(() => finish, "cancellation while waiting for the final utterance");
        }
    }

    private enum Script
    {
        Success,
        MissingTurnComplete,
        ReleaseAfterPause,
        ReceiveFailure,
        Timeout,
        BlockedInput,
        Cancel,
        BatchFallback,
        InterimOnlyFallback,
        Disconnect,
    }

    private static async Task ControllerChecks()
    {
        foreach (var scenario in Enum.GetValues<Script>())
        {
            var live = new FakeLive();
            var log = new Logger();
            var settings = new SettingsStore(log, new FakeSecrets());
            // In-memory settings only: never Load/Save the user's API key or preferences.
            settings.Current.ApiKeyEncrypted = "synthetic";
            settings.Current.ActivationMode = ActivationMode.Toggle;
            settings.Current.LiveTyping = true;
            settings.Current.LiveModel = scenario == Script.InterimOnlyFallback ? LiveModel.TranscribeLive : LiveModel.FlashLive;
            using var clients = new GeminiClientProvider(settings);
            var hotkeys = new FakeHotkeys();
            var recorder = new FakeRecorder();
            var overlay = new FakeOverlay();
            var injector = new FakeInjector(scenario == Script.BlockedInput);
            LiveModel? connectedModel = null;
            var controller = new DictationController(log, settings, hotkeys, recorder,
                new TranscriptionService(log, clients),
                (model, _, _) => { connectedModel = model; return Task.FromResult(live.Session); },
                injector, overlay, overlay);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.DictationCompleted += () => completed.TrySetResult();
            controller.Initialize();
            hotkeys.Press();

            var expectedText = "synthetic controller text";
            switch (scenario)
            {
                case Script.BatchFallback:
                case Script.InterimOnlyFallback:
                    expectedText = "";
                    break;
                case Script.ReleaseAfterPause:
                    live.Send(FlashUtterance("synthetic controller text"));
                    break;
                case Script.Success:
                    live.Send(Final("synthetic controller text"));
                    live.OnStreamEnd = () => live.Send(TurnComplete());
                    break;
                case Script.MissingTurnComplete:
                    live.Send(Start(), Final("synthetic controller text"), End(), GenerationComplete(), Start());
                    live.OnStreamEnd = () => live.Send(Final("synthetic tail"), End(), GenerationComplete());
                    expectedText = "synthetic controller text| synthetic tail";
                    break;
                case Script.Timeout:
                    live.Send(Start(), Final("synthetic controller text")); // utterance never closes
                    break;
                default:
                    live.Send(Final("synthetic controller text"));
                    break;
            }
            if (expectedText.Length > 0)
            {
                await injector.Attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            switch (scenario)
            {
                case Script.ReceiveFailure:
                    live.Messages.Writer.TryComplete(new IOException("synthetic receive failure"));
                    break;
                case Script.Disconnect:
                    live.Send((LiveServerMessage?)null);
                    break;
                case Script.Cancel:
                    overlay.Cancel();
                    break;
                case Script.BlockedInput:
                    break; // the controller aborts the dictation itself; a press here would start a new one
                case Script.BatchFallback:
                    live.Messages.Writer.TryComplete(new IOException("synthetic receive failure"));
                    await live.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(recorder.Recording, "live failure before text keeps recording for fallback");
                    // Force the real batch path to fail at key lookup, before any network call.
                    settings.Current.ApiKeyEncrypted = null;
                    hotkeys.Press();
                    break;
                case Script.InterimOnlyFallback:
                    live.Send(Start(), Interim("synthetic"), Interim("synthetic interim"));
                    live.OnStreamEnd = () =>
                    {
                        settings.Current.ApiKeyEncrypted = null; // batch fallback fails before any network call
                        live.Send(End());
                    };
                    await Task.Delay(100);
                    hotkeys.Press();
                    break;
                default:
                    hotkeys.Press();
                    break;
            }
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var name = $"controller {scenario}";
            Check(!recorder.Recording, $"{name}: recorder stopped");
            Check(connectedModel == settings.Current.LiveModel, $"{name}: selected live model connected");
            Check(overlay.Done == (scenario is Script.Success or Script.MissingTurnComplete or Script.ReleaseAfterPause ? 1 : 0),
                $"{name}: correct success status");
            var expectedError = scenario switch
            {
                Script.BlockedInput => "synthetic blocked input",
                Script.ReceiveFailure or Script.Timeout or Script.Disconnect => "Live typing did not finish",
                Script.BatchFallback or Script.InterimOnlyFallback => "No API key configured",
                _ => null,
            };
            Check(expectedError is null ? overlay.Error is null : overlay.Error?.StartsWith(expectedError) == true,
                $"{name}: correct error or cancellation outcome");
            Check(string.Join("|", injector.Texts) == expectedText, $"{name}: text injected exactly once, never interim");
            if (scenario is Script.MissingTurnComplete or Script.ReleaseAfterPause)
            {
                Check(watch.ElapsedMilliseconds < 2500, $"{name}: no wait for the drain timeout");
            }
            await live.Session.DisposeAsync();
        }
    }

    private sealed class FakeSecrets : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string ciphertext) => ciphertext;
    }

    private sealed class FakeHotkeys : IHotkeyService
    {
        public event Action? Pressed;
        public event Action<TimeSpan>? Released { add { } remove { } }
        public void Press() => Pressed?.Invoke();
    }

    private sealed class FakeRecorder : IRecorderService
    {
        public bool Recording;
        public float CurrentLevel => 0;
        public event Action? MaxDurationReached { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public event Action<byte[]>? PcmChunkAvailable { add { } remove { } }
        public void Start() => Recording = true;
        public void Cancel() => Recording = false;
        public byte[]? Stop()
        {
            Recording = false;
            return Wav(3, t => t < 2 ? .04 + .02 * Math.Sin(t * 20) : .002);
        }
    }

    private sealed class FakeInjector(bool fail) : ITextInjector
    {
        public readonly TaskCompletionSource Attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Texts = [];
        public Task InjectAsync(string text, bool useUnicodeTyping)
        {
            lock (Texts) Texts.Add(text);
            Attempted.TrySetResult();
            return fail ? Task.FromException(new TextInjectionException("synthetic blocked input", false))
                : Task.CompletedTask;
        }
    }

    private sealed class FakeOverlay : IDictationOverlay, ITrayNotifier
    {
        public int Done;
        public string? Error;
        public event Action? CancelRequested;
        public void Cancel() => CancelRequested?.Invoke();
        public void ShowRecording(Func<float> levelSource) { }
        public void ShowTranscribing() { }
        public void ShowDone() => Done++;
        public void ShowError(string message) => Error = message;
        public void ShowError(string title, string message) { }
        public void Hide() { }
    }

    private static async Task InjectionChecks()
    {
        // Use the real STA clipboard path, restoring the user's data afterwards. Native
        // input is replaced at its boundary, so no keys reach the user's focused app.
        var source = Clipboard.GetDataObject();
        var original = new DataObject();
        if (source is not null)
        {
            foreach (var format in source.GetFormats(autoConvert: false))
            {
                original.SetData(format, source.GetData(format, autoConvert: false), autoConvert: false);
            }
        }
        try
        {
            const string transcript = "Synthetic regression transcript";
            Clipboard.SetText("synthetic clipboard backup");
            var blocked = new InjectionService(new Logger(), _ => 0);
            var error = await Throws<TextInjectionException>(() => blocked.InjectAsync(transcript, false),
                "blocked paste reports failure");
            Check(!error.MayHaveInjectedText, "zero input is distinguished from partial input");
            await Task.Delay(350);
            Check(Clipboard.GetText() == transcript, "blocked paste leaves recoverable transcript on clipboard");

            var batches = 0;
            var partial = new InjectionService(new Logger(), inputs =>
            {
                if (inputs.All(i => i.U.ki.wVk != 0)) return (uint)inputs.Length;
                return ++batches == 1 ? (uint)inputs.Length : 0;
            });
            var longText = new string('x', 80);
            error = await Throws<TextInjectionException>(() => partial.InjectAsync(longText, true),
                "partly blocked Unicode typing reports failure");
            Check(error.MayHaveInjectedText && batches == 2, "partial Unicode input stops without replaying the prefix");
            Check(Clipboard.GetText() == longText, "partial Unicode input keeps a recovery copy");

            Clipboard.SetText("synthetic clipboard backup");
            var success = new InjectionService(new Logger(), inputs => (uint)inputs.Length);
            await success.InjectAsync(transcript, false);
            Check(Clipboard.GetText() == "synthetic clipboard backup", "successful paste restores clipboard");
            await success.InjectAsync(transcript, true);
            Check(Clipboard.GetText() == "synthetic clipboard backup", "successful Unicode typing leaves clipboard alone");
        }
        finally
        {
            if (source is null) Clipboard.Clear();
            else Clipboard.SetDataObject(original, true);
        }
    }
}
