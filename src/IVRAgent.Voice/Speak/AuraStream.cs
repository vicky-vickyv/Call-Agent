using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Speak;

public sealed record SpeakResult(long? FirstTextSentMs, long? FirstAudioMs, long TotalMs, int Chars, int AudioBytes, int Flushes);

// The agent's voice for one call: one Deepgram Aura WebSocket kept open for the whole call.
//
// A reply arrives as sentences (GPT is still writing the later ones). Each goes to Aura as a Speak message
// at once; Flush follows the FIRST sentence, so it starts playing right away, and the rest at the end.
// Audio frames are handed to onAudio as they arrive. SpeakAsync returns when Aura has said Flushed for
// every flush, so the whole reply has been delivered.
//
// Rules learned in the earlier project:
//   • a reply that is cut off after text was sent retires the connection: Deepgram's Clear does not stop text it
//     is already synthesizing, and the stale audio would play at the start of the next reply. A reply cut off
//     BEFORE anything was sent (a turn joined with the next words while GPT was still starting) leaves a clean
//     connection, which is kept: a fresh one costs ~1 s;
//   • a connection near Deepgram's per-minute limits (20 flushes, 2400 characters) is replaced between replies
//     rather than stalling in the middle of one;
//   • one Speak is at most 2000 characters, so longer text is split.
//
// One reply at a time; a second SpeakAsync waits for the first. But the sentences of every reply are read
// from the moment SpeakAsync is called, so GPT never waits for the lock or for a connection.
public sealed class AuraStream : IAsyncDisposable
{
    public const string Service = "Deepgram TTS";
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly IAuraSocketFactory _sockets;
    private readonly DeepgramOptions _options;
    private readonly AudioFormat _format;
    private readonly string _tag;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _speakLock = new(1, 1);
    private readonly Queue<(long At, int Chars, int Flushes)> _usage = new();
    private Connection? _connection;
    private bool _disposed;

    // The next connection, opened in the background the moment it is known to be needed: a reply was cut off (its connection is retired), or the
    // last minute's use is near Deepgram's limits. The next reply takes it instead of paying ~1 s for a handshake while the caller waits; by
    // then GPT has usually been writing for longer than the handshake takes. The old connection is closed in the background too.
    private Task<Connection?>? _next;

    private readonly string _model;

    // The Aura model this call speaks with (for the cache of fixed lines, SpeechCache)
    public string Voice => _model;

    // voice: the flow's voice for this call (an Aura model, or an old OpenAI voice name that is mapped); null = default
    public AuraStream(IAuraSocketFactory sockets, IOptions<DeepgramOptions> options, AudioFormat format, string tag, ILogger<AuraStream> logger, string? voice = null)
    {
        _sockets = sockets;
        _options = options.Value;
        _format = format;
        _tag = tag;
        _logger = logger;
        _model = _options.Tts.ResolveVoice(voice, out var usedDefault);
        if (usedDefault && !string.IsNullOrWhiteSpace(voice))
            _logger.LogWarning("TTS [{Tag}] the flow's voice \"{Voice}\" is not an Aura voice, so {Model} is used", tag, voice, _model);
    }

    // Connects now, so the first reply does not pay for the handshake
    public async Task WarmAsync(CancellationToken ct) => await EnsureConnectedAsync(ct);

    public async Task<SpeakResult> SpeakAsync(IAsyncEnumerable<string> sentences, Func<byte[], ValueTask> onAudio, CancellationToken ct)
    {
        // The sentences are read into a queue from the very start, on their own task. GPT is therefore already
        // writing while this reply waits for the previous one to let go, for the limit check and for the
        // connection (~1 s when a fresh one is needed). Nothing is sent to Deepgram earlier than before.
        var queue = Channel.CreateUnbounded<string>();
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = Task.Run(async () =>
        {
            try
            {
                await foreach (var sentence in sentences.WithCancellation(pumpCts.Token))
                    queue.Writer.TryWrite(sentence);
                queue.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                queue.Writer.TryComplete(ex);   // the sender sees it after the sentences that came before it
            }
        }, CancellationToken.None);

        try
        {
            await _speakLock.WaitAsync(ct);
            try
            {
                return await SpeakCoreAsync(queue.Reader, onAudio, ct);
            }
            finally
            {
                _speakLock.Release();
            }
        }
        finally
        {
            pumpCts.Cancel();
            await pump;   // never throws: the pump reports through the queue
        }
    }

    private async Task<SpeakResult> SpeakCoreAsync(ChannelReader<string> sentences, Func<byte[], ValueTask> onAudio, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        await ReplaceIfNearLimitAsync();
        var conn = await EnsureConnectedAsync(ct);
        conn.DiscardQueued();

        var state = new ReplyState();
        var tts = _options.Tts;
        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sender = Task.Run(async () =>
        {
            try
            {
                var count = 0;
                var firstFlushed = false;
                await foreach (var sentence in sentences.ReadAllAsync(sendCts.Token))
                {
                    state.Touched = true;   // from here on Deepgram may hold text of this reply
                    var voiced = SpokenFigures.ForSpeech(sentence, tts.FiguresAsWords, tts.NumberNames);
                    foreach (var piece in AuraProtocol.SplitForSpeak(voiced, tts.MaxChars))
                    {
                        await conn.SendAsync(AuraProtocol.Speak(piece), sendCts.Token);
                        state.Chars += piece.Length;
                        state.FirstTextSentMs ??= watch.ElapsedMilliseconds;
                    }

                    if (++count == 1 && tts.FlushAfterFirstSentence)
                    {
                        await conn.SendAsync(AuraProtocol.FlushMessage, sendCts.Token);
                        Interlocked.Increment(ref state.FlushesSent);
                        firstFlushed = true;
                    }
                }

                if (count > 1 || (count == 1 && !firstFlushed))
                {
                    await conn.SendAsync(AuraProtocol.FlushMessage, sendCts.Token);
                    Interlocked.Increment(ref state.FlushesSent);
                }
            }
            catch (Exception ex)
            {
                state.SendError = ex;
            }
            finally
            {
                Volatile.Write(ref state.SendDone, true);
                conn.Wake();
            }
        }, CancellationToken.None);

        Exception? failure = null;
        try
        {
            while (!(Volatile.Read(ref state.SendDone) && Volatile.Read(ref state.Flushed) >= Volatile.Read(ref state.FlushesSent)))
            {
                // Audio is on its way once text has been flushed; before that we are waiting on GPT
                var outstanding = Volatile.Read(ref state.FlushesSent) > Volatile.Read(ref state.Flushed);
                var wait = TimeSpan.FromMilliseconds(outstanding ? tts.FrameTimeoutMs : tts.WaitForTextMs);
                var frame = await conn.ReadAsync(wait, ct)
                            ?? throw new VoiceServiceException(Service, conn.FailureReason ?? "Aura closed the connection");

                if (frame.IsWake)
                    continue;
                if (frame.Audio is { } audio)
                {
                    state.FirstAudioMs ??= watch.ElapsedMilliseconds;
                    state.AudioBytes += audio.Length;
                    await onAudio(audio);
                    continue;
                }

                switch (AuraProtocol.Parse(frame.Text!))
                {
                    case AuraFlushed:
                        Interlocked.Increment(ref state.Flushed);
                        break;
                    case AuraWarning w:
                        _logger.LogWarning("TTS [{Tag}] Aura warning {Code}: {Description}", _tag, w.Code, w.Description);
                        break;
                }
            }

            if (state.SendError is { } sendError)
                throw sendError;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // Stop the sender first: only then is it certain whether any text of this reply reached Deepgram
        sendCts.Cancel();
        try { await sender; } catch { /* reported through SendError */ }

        if (failure is not null)
        {
            // Cut off, failed or timed out. If text or audio of this reply may still be in flight at Deepgram the
            // connection is not reused (stale audio would play at the start of the next reply). If nothing was sent
            // on it, it is clean and stays: replacing it cost ~1 s on the first live call, in the middle of a turn.
            if (state.Touched || state.AudioBytes > 0 || conn.IsDead)
            {
                Retire();
                OpenNext();   // the next reply (the answer to whatever cut this one off) gets a connection that is already on its way
            }
            else
                _logger.LogDebug("TTS [{Tag}] reply ended before any text was sent ({Reason}): the Aura connection is kept", _tag, failure.GetType().Name);

            if (failure is TimeoutException timeout)
                throw new VoiceServiceException(Service, timeout.Message);
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        _usage.Enqueue((Stopwatch.GetTimestamp(), state.Chars, state.FlushesSent));
        if (NearLimit())
            OpenNext();   // the next reply will need a fresh connection: it is opened now, while the caller listens
        var result = new SpeakResult(state.FirstTextSentMs, state.FirstAudioMs, watch.ElapsedMilliseconds,
            state.Chars, state.AudioBytes, state.FlushesSent);
        _logger.LogInformation("TTS [{Tag}] spoke {Chars} characters: first text sent at {Text} ms, first audio at {Audio} ms, done in {Total} ms, {Seconds:0.00} s of audio, {Flushes} flush(es)",
            _tag, result.Chars, result.FirstTextSentMs, result.FirstAudioMs, result.TotalMs, _format.SecondsOf(result.AudioBytes), result.Flushes);
        return result;
    }

    private sealed class ReplyState
    {
        public int FlushesSent;
        public int Flushed;
        public int Chars;
        public int AudioBytes;
        public long? FirstTextSentMs;
        public long? FirstAudioMs;
        public bool SendDone;
        public bool Touched;   // the first sentence was taken to be sent: Deepgram may hold text of this reply
        public Exception? SendError;
    }

    // ── the connection ────────────────────────────────────────────────────────

    private async Task<Connection> EnsureConnectedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connection is { IsDead: false } open)
            return open;

        if (_connection is not null)
        {
            _logger.LogWarning("TTS [{Tag}] the connection was lost ({Reason}); opening a new one", _tag, _connection.FailureReason);
            Retire();
        }

        // the connection opened in the background: ready, or still opening (it started before this reply, so it is ready sooner than a new one)
        if (_next is { } next)
        {
            _next = null;
            Connection? taken;
            try
            {
                taken = await next.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                _ = CloseWhenOpenedAsync(next);
                throw;
            }
            if (taken is { IsDead: false })
            {
                _connection = taken;
                _logger.LogInformation("TTS [{Tag}] took the Aura connection opened in the background: no handshake for this reply", _tag);
                return taken;
            }
            if (taken is not null)
                _ = CloseAsync(taken);
        }

        _connection = await ConnectAsync(ct);
        return _connection;
    }

    // Opens the next connection in the background (once: one at a time). A failure is only logged: the reply that needs it connects itself.
    private void OpenNext()
    {
        if (_disposed || _next is not null)
            return;
        _next = Task.Run(async () =>
        {
            try
            {
                return await ConnectAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("TTS [{Tag}] the Aura connection opened in the background failed: {Error} (the next reply connects itself)", _tag, ex.Message);
                return null;
            }
        });
    }

    private async Task<Connection> ConnectAsync(CancellationToken ct)
    {
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new VoiceServiceException(Service, "Deepgram:ApiKey missing: add it to appsettings.Development.json");
        if (!AuraProtocol.IsSupported(_format))
            throw new VoiceServiceException(Service, $"Aura cannot stream {_format}");

        var uri = AuraProtocol.BuildUri(_options.Tts, _format, _model);
        var watch = Stopwatch.StartNew();
        var connection = new Connection(_sockets.Create());
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(_options.Tts.ConnectTimeoutMs);
            await connection.ConnectAsync(uri, key, connectCts.Token);
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync();
            var reason = ex is OperationCanceledException && !ct.IsCancellationRequested
                ? $"no connection within {_options.Tts.ConnectTimeoutMs} ms"
                : ex.Message;
            _logger.LogWarning("TTS [{Tag}] could not connect to Aura: {Reason}", _tag, reason);
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            throw new VoiceServiceException(Service, $"could not connect to Aura: {reason}");
        }

        _logger.LogInformation("TTS [{Tag}] Aura stream connected in {Ms} ms (model {Model}, {Format})",
            _tag, watch.ElapsedMilliseconds, _model, _format);
        return connection;
    }

    // The connection is no longer used. It is closed in the background: closing stops Deepgram at once (the socket's cancellation comes
    // first), but waiting for the goodbye of the other side would hold up the next reply by up to a second.
    private void Retire()
    {
        var old = _connection;
        _connection = null;
        if (old is not null)
            _ = CloseAsync(old);
    }

    private async Task CloseAsync(Connection connection)
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug("TTS [{Tag}] closing an Aura connection failed: {Error}", _tag, ex.Message);
        }
    }

    private async Task CloseWhenOpenedAsync(Task<Connection?> opening)
    {
        if (await opening is { } connection)
            await CloseAsync(connection);
    }

    // Deepgram's limits are per connection and per minute: the last minute's use is near them
    private bool NearLimit()
    {
        var now = Stopwatch.GetTimestamp();
        while (_usage.Count > 0 && Stopwatch.GetElapsedTime(_usage.Peek().At, now) > Window)
            _usage.Dequeue();
        if (_usage.Count == 0)
            return false;
        return _usage.Sum(u => u.Flushes) + 3 > _options.Tts.FlushesPerMinute || _usage.Sum(u => u.Chars) + 600 > _options.Tts.CharsPerMinute;
    }

    // Between replies is the safe time to start afresh (the connection opened in the background, when the last reply saw this coming)
    private Task ReplaceIfNearLimitAsync()
    {
        if (_connection is null || !NearLimit())
            return Task.CompletedTask;
        _logger.LogInformation("TTS [{Tag}] a fresh Aura connection for this reply: {Flushes} flushes and {Chars} characters in the last minute are near Deepgram's limits",
            _tag, _usage.Sum(u => u.Flushes), _usage.Sum(u => u.Chars));
        Retire();
        _usage.Clear();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        var old = _connection;
        _connection = null;
        if (old is not null)
            await CloseAsync(old);
        if (_next is { } next)
            await CloseWhenOpenedAsync(next);
        _speakLock.Dispose();
    }

    // One socket and the reader task that turns what Aura sends into a queue of frames
    private sealed class Connection : IAsyncDisposable
    {
        private readonly IAuraSocket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Channel<AuraFrame> _frames = Channel.CreateUnbounded<AuraFrame>();
        private Task _reader = Task.CompletedTask;
        private int _dead;
        private int _disposeStarted;

        public Connection(IAuraSocket socket) => _socket = socket;

        public bool IsDead => Volatile.Read(ref _dead) == 1;
        public string? FailureReason { get; private set; }

        public async Task ConnectAsync(Uri uri, string apiKey, CancellationToken ct)
        {
            await _socket.ConnectAsync(uri, apiKey, ct);
            _reader = Task.Run(ReadLoopAsync);
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var frame = await _socket.ReceiveAsync(_cts.Token);
                    if (frame is null)
                    {
                        MarkDead("Deepgram closed the connection");
                        return;
                    }
                    _frames.Writer.TryWrite(frame.Value);
                }
            }
            catch (OperationCanceledException)
            {
                // retired
            }
            catch (Exception ex)
            {
                MarkDead($"connection failed: {ex.Message}");
            }
            finally
            {
                _frames.Writer.TryComplete();
            }
        }

        private void MarkDead(string reason)
        {
            if (Interlocked.Exchange(ref _dead, 1) == 1)
                return;
            FailureReason = reason;
            _frames.Writer.TryComplete();
        }

        public ValueTask SendAsync(string json, CancellationToken ct) => _socket.SendTextAsync(json, ct);

        public void Wake() => _frames.Writer.TryWrite(AuraFrame.Wake);

        // Anything left from before (Metadata, a late frame) is not part of the next reply
        public void DiscardQueued()
        {
            while (_frames.Reader.TryRead(out _)) { }
        }

        // The next frame; null once the connection has closed. TimeoutException when nothing arrives in time.
        public async ValueTask<AuraFrame?> ReadAsync(TimeSpan timeout, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await _frames.Reader.ReadAsync(timeoutCts.Token);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Aura sent nothing for {timeout.TotalSeconds:0} s");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) == 1)
                return;
            Interlocked.Exchange(ref _dead, 1);
            _cts.Cancel();   // Deepgram drops text it is still synthesizing when the socket closes
            try
            {
                using var closeCts = new CancellationTokenSource(1000);
                await _socket.CloseAsync(closeCts.Token);
            }
            catch
            {
                // best effort
            }
            try { await _reader; } catch { /* nothing left to report */ }
            _frames.Writer.TryComplete();
            await _socket.DisposeAsync();
            _cts.Dispose();
        }
    }
}
