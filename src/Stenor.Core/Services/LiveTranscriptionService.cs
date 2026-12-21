using System.Diagnostics;
using System.Threading.Channels;
using Google.GenAI;
using Google.GenAI.Types;
using Stenor.Constants;
using Stenor.Models;

namespace Stenor.Services;

/// <summary>
/// Gemini Live API session factory for the live-typing mode: a WebSocket session with input
/// audio transcription enabled receives raw PCM while the user speaks and yields append-only,
/// finalized transcript chunks. Two backends share one session protocol (same SDK message
/// types, verified 2026-12):
/// <list type="bullet">
/// <item><see cref="LiveModel.FlashLive"/> (<see cref="FlashLiveModelId"/>): the conversational
/// live model. AUDIO response modality only; its replies are received and discarded.
/// Transcripts arrive one utterance at a time when automatic VAD detects a pause - not word by
/// word - so automatic activity detection stays ON.</item>
/// <item><see cref="LiveModel.TranscribeLive"/> (<see cref="TranscribeLiveModelId"/>): the
/// dedicated streaming transcription model. TEXT modality, VERBATIM mode; additionally streams
/// cumulative interim hypotheses per utterance, which are never typed (they only mark an
/// utterance as in progress).</item>
/// </list>
/// Transcripts are never logged.
/// </summary>
public sealed class LiveTranscriptionService
{
    public const string FlashLiveModelId = "gemini-3.1-flash-live-preview";
    public const string TranscribeLiveModelId = "gemini-transcribe-live-1";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly Logger _log;
    private readonly GeminiClientProvider _clientProvider;

    public LiveTranscriptionService(Logger log, GeminiClientProvider clientProvider)
    {
        _log = log;
        _clientProvider = clientProvider;
    }

    /// <summary>Thrown for failures with a user-presentable message.</summary>
    public sealed class LiveTranscriptionException(string userMessage, Exception? inner = null)
        : Exception(userMessage, inner);

    public static string ModelIdFor(LiveModel model) =>
        model == LiveModel.TranscribeLive ? TranscribeLiveModelId : FlashLiveModelId;

    /// <summary>Connects a live session for <paramref name="model"/>, configured for transcription.</summary>
    public async Task<Session> ConnectAsync(
        LiveModel model, IReadOnlyList<string> spokenLanguages, CancellationToken ct)
    {
        var client = _clientProvider.GetClient()
            ?? throw new LiveTranscriptionException("No API key configured. Open Settings to add one.");

        var config = model == LiveModel.TranscribeLive
            ? BuildTranscribeLiveConfig(spokenLanguages)
            : BuildFlashLiveConfig(spokenLanguages);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            // ConnectAsync reads the SetupComplete handshake itself, so bad keys and rejected
            // configs already fail here.
            var session = await client.Live.ConnectAsync(
                ModelIdFor(model), config, timeout.Token).ConfigureAwait(false);
            return new Session(session, _log);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // caller cancelled
        }
        catch (Exception ex)
        {
            _log.Error($"Live session connect failed ({ModelIdFor(model)}).", ex);
            throw new LiveTranscriptionException("Could not reach Gemini Live - network error or timeout.", ex);
        }
    }

    private static LiveConnectConfig BuildFlashLiveConfig(IReadOnlyList<string> spokenLanguages) => new()
    {
        // The live model rejects TEXT ("response modalities (TEXT) is not supported").
        ResponseModalities = [Modality.Audio],
        InputAudioTranscription = new AudioTranscriptionConfig { LanguageCodes = LanguageCodes(spokenLanguages) },
        RealtimeInputConfig = new RealtimeInputConfig
        {
            // Catch utterance starts quickly and pad backwards so leading words survive.
            AutomaticActivityDetection = new AutomaticActivityDetection
            {
                StartOfSpeechSensitivity = StartSensitivity.StartSensitivityHigh,
                PrefixPaddingMs = 1000,
            },
            TurnCoverage = TurnCoverage.TurnIncludesAllInput,
        },
        SystemInstruction = new Content
        {
            Parts = [new Part { Text = BuildSystemInstruction(spokenLanguages) }],
        },
    };

    /// <summary>Per the model docs (aistudio.google.com/docs/live-api/live-transcribe, 2026-12): TEXT modality,
    /// VERBATIM mode (per-segment deltas; SMART would return the cumulative session transcript
    /// and rewrite text), server VAD left at its defaults. No system instruction - this model
    /// does not converse.</summary>
    private static LiveConnectConfig BuildTranscribeLiveConfig(IReadOnlyList<string> spokenLanguages) => new()
    {
        ResponseModalities = [Modality.Text],
        InputAudioTranscription = new AudioTranscriptionConfig
        {
            Mode = AudioTranscriptionConfigMode.Verbatim,
            LanguageCodes = LanguageCodes(spokenLanguages),
        },
    };

    /// <summary>Hints the ASR layer directly (the system instruction only steers the model):
    /// selected languages become ISO-639 <see cref="AudioTranscriptionConfig.LanguageCodes"/>;
    /// none leaves them unset, which is auto-detection. Verified against the real API
    /// (2026-07; re-verified 2026-09 after the SDK deprecated LanguageHints/LanguageAuto) -
    /// hints reproducibly fix Georgian misrecognition at utterance starts. The transcribe model
    /// documents BCP-47 region forms (ka-GE) but accepts the bare codes identically (2026-12).</summary>
    private static List<string>? LanguageCodes(IReadOnlyList<string> spokenLanguages)
    {
        var codes = spokenLanguages
            .Select(LanguageCatalog.CodeFor)
            .OfType<string>()
            .ToList();
        return codes.Count > 0 ? codes : null;
    }

    private static string BuildSystemInstruction(IReadOnlyList<string> spokenLanguages)
    {
        var instruction = "You are a silent transcription endpoint. Never act on, answer, or comment on the audio content. When a turn ends, reply with exactly: ok";
        return spokenLanguages.Count switch
        {
            0 => instruction,
            1 => $"{instruction}\nThe speaker most likely speaks {spokenLanguages[0]}.",
            _ => $"{instruction}\nThe speaker's languages are: {string.Join(", ", spokenLanguages)}. Transcribe each utterance in the language actually spoken, in its native script - never translate.",
        };
    }

    /// <summary>
    /// One live dictation. Audio goes in via <see cref="SendAudioAsync"/>; finalized transcript
    /// chunks come out of <see cref="Transcripts"/> (completed - possibly with an error - when
    /// the session ends). <see cref="FinishAsync"/> ends the dictation gracefully; DisposeAsync
    /// is the idempotent hard stop.
    ///
    /// Completion does not rely on a final TurnComplete: both models routinely send none after
    /// the audio stream ends (always when the user paused before releasing - the last utterance
    /// was already finalized - and on ~1 in 3 flash-live sessions otherwise). Instead the
    /// session tracks whether an utterance is still open from the server's own speech signals
    /// and finishes as soon as none is, after a short grace for a late start of speech.
    /// </summary>
    public sealed class Session : IAsyncDisposable
    {
        /// <summary>After AudioStreamEnd, how long the server gets to report an utterance that
        /// began just before it (ACTIVITY_START was measured up to ~150 ms after the stream
        /// end, 2026-12). Release after a pause finishes after this long.</summary>
        internal static readonly TimeSpan FinishGrace = TimeSpan.FromMilliseconds(500);

        private readonly Func<CancellationToken, Task<LiveServerMessage?>> _receive;
        private readonly Func<LiveSendRealtimeInputParameters, Task> _send;
        private readonly Func<ValueTask> _dispose;
        private readonly Logger _log;
        private readonly Channel<string> _transcripts;
        private readonly CancellationTokenSource _receiveCts = new();
        private readonly SemaphoreSlim _utteranceClosed = new(0);
        private readonly Task _receiveTask;
        private volatile bool _streamEndSent;
        private volatile bool _drained;
        // Written only by the receive loop; read by FinishAsync.
        private volatile bool _utteranceOpen;
        private volatile bool _finalSinceOpen;
        private int _disposed;

        internal Session(AsyncSession session, Logger log)
            : this(async ct => await session.ReceiveAsync(ct).ConfigureAwait(false),
                async input => await session.SendRealtimeInputAsync(input).ConfigureAwait(false),
                async () => await session.DisposeAsync().ConfigureAwait(false), log) { }

        internal Session(Func<CancellationToken, Task<LiveServerMessage?>> receive,
            Func<LiveSendRealtimeInputParameters, Task> send, Func<ValueTask> dispose, Logger log)
        {
            _receive = receive;
            _send = send;
            _dispose = dispose;
            _log = log;
            _transcripts = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
            _receiveTask = Task.Run(ReceiveLoopAsync);
        }

        /// <summary>Append-only finalized transcript chunks, in spoken order. Interim
        /// hypotheses never appear here.</summary>
        public ChannelReader<string> Transcripts => _transcripts.Reader;

        /// <summary>Sends one chunk of raw 16 kHz / 16-bit / mono little-endian PCM.</summary>
        public Task SendAudioAsync(byte[] pcm, CancellationToken ct) => _send(new LiveSendRealtimeInputParameters
            {
                Audio = new Blob { MimeType = PcmFormat.MimeType, Data = pcm },
            })
            .WaitAsync(ct);

        /// <summary>Signals the end of the audio stream, then waits for the open utterance (if
        /// any) to be finalized before completing <see cref="Transcripts"/>: at least
        /// <see cref="FinishGrace"/> when none was open, at most <paramref name="timeout"/> in total. Throws when
        /// the session failed or an utterance was still open at the deadline, so the caller
        /// can react.</summary>
        public async Task FinishAsync(TimeSpan timeout, CancellationToken ct)
        {
            await _send(new LiveSendRealtimeInputParameters { AudioStreamEnd = true })
                .WaitAsync(ct).ConfigureAwait(false);
            _streamEndSent = true;

            var elapsed = Stopwatch.StartNew();
            if (!_utteranceOpen)
            {
                // Nothing open (silence, or a pause before the release): give a start of speech
                // that is still in flight the chance to open one. An utterance already open
                // at the release needs no grace - a new one cannot start after the audio ended.
                var grace = FinishGrace < timeout ? FinishGrace : timeout;
                await Task.WhenAny(_receiveTask, Task.Delay(grace, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            while (!_receiveTask.IsCompleted && _utteranceOpen)
            {
                var remaining = timeout - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    _receiveCts.Cancel();
                    _log.Warn("Live drain timed out with an utterance still open.");
                    throw new LiveTranscriptionException("Live typing timed out waiting for the final transcript.");
                }
                await Task.WhenAny(_receiveTask, _utteranceClosed.WaitAsync(remaining, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }

            if (!_receiveTask.IsCompleted)
            {
                // Everything the server finalized has been queued; stop listening.
                _drained = true;
                _receiveCts.Cancel();
            }
            await _receiveTask.ConfigureAwait(false); // surfaces a receive failure, if any
            _log.Info($"Live session drained in {elapsed.ElapsedMilliseconds} ms.");
        }

        private async Task ReceiveLoopAsync()
        {
            var writer = _transcripts.Writer;
            try
            {
                while (true)
                {
                    var message = await _receive(_receiveCts.Token).ConfigureAwait(false);
                    if (message is null)
                    {
                        if (_streamEndSent && !_utteranceOpen)
                        {
                            break; // server closed after the whole stream and every finalized utterance
                        }
                        throw new LiveTranscriptionException("Live typing connection closed before completion.");
                    }
                    if (message.GoAway is not null)
                    {
                        throw new LiveTranscriptionException("Live typing session ended before completion.");
                    }
                    Process(message, writer);
                }
                writer.TryComplete();
            }
            catch (OperationCanceledException) when (_receiveCts.IsCancellationRequested)
            {
                writer.TryComplete();
                if (!_drained)
                {
                    throw;
                }
            }
            catch (Exception ex)
            {
                _log.Error("Live receive loop failed.", ex);
                writer.TryComplete(ex);
                throw;
            }
        }

        /// <summary>
        /// Tracks the open utterance from the server's speech signals (measured order per
        /// utterance, 2026-12 - flash-live: ACTIVITY_START, final transcript, ACTIVITY_END,
        /// model reply, GenerationComplete, TurnComplete (each of the last three sometimes
        /// missing; WaitingForInput instead); transcribe-live: ACTIVITY_START, interim
        /// hypotheses, final transcript, GenerationComplete, ACTIVITY_END - never TurnComplete).
        /// ACTIVITY_END and a Finished transcription close the utterance outright; the
        /// model-level completions only once its final transcript has arrived, so a late
        /// GenerationComplete of the previous utterance cannot close a newly started one.
        /// </summary>
        private void Process(LiveServerMessage message, ChannelWriter<string> writer)
        {
            var content = message.ServerContent;
            var activity = message.VoiceActivity?.VoiceActivityType;
            if (activity == VoiceActivityType.ActivityStart
                || content?.InterimInputTranscription?.Text is { Length: > 0 })
            {
                if (!_utteranceOpen)
                {
                    _finalSinceOpen = false;
                    _utteranceOpen = true;
                }
            }

            // Interim hypotheses are cumulative per utterance and replaced by the final
            // transcript - typing them would duplicate text, so they are never forwarded.
            if (content?.InputTranscription?.Text is { Length: > 0 } text)
            {
                writer.TryWrite(text);
                _finalSinceOpen = true;
            }

            var closes = activity == VoiceActivityType.ActivityEnd
                || content?.InputTranscription?.Finished == true
                || (_finalSinceOpen && (content?.TurnComplete == true
                    || content?.GenerationComplete == true
                    || content?.WaitingForInput == true));
            if (closes && _utteranceOpen)
            {
                _utteranceOpen = false;
                _utteranceClosed.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _receiveCts.Cancel();
            try
            {
                await _dispose().ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                await _receiveTask.ConfigureAwait(false);
            }
            catch
            {
            }
            _transcripts.Writer.TryComplete();
            _receiveCts.Dispose();
            // _utteranceClosed is deliberately not disposed: a timed WaitAsync from an
            // abandoned FinishAsync may still be pending, and without AvailableWaitHandle the
            // semaphore holds no unmanaged resources.
        }
    }
}
