using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Listen;

// The agent's ears for one call: one Deepgram Flux WebSocket kept open for the whole call.
//
// Twilio's 20 ms frames go in through SendAudio (never blocks; if the connection falls behind, the oldest
// audio is dropped and counted) and are sent on in ChunkMs pieces (Deepgram: "80 ms strongly recommended").
// Everything Flux says about the caller comes out of Turns: StartOfTurn, Update, EagerEndOfTurn,
// TurnResumed and EndOfTurn. Turns completes when the connection ends; FailureReason then says why
// (null = closed normally).
//
// Twilio sends audio all the time, silence included, so no keep-alive is needed.
public sealed class FluxStream : IAsyncDisposable
{
    public const string Service = "Deepgram STT";

    private readonly IFluxSocketFactory _sockets;
    private readonly DeepgramOptions _options;
    private readonly AudioFormat _format;
    private readonly string _tag;
    private readonly ILogger _logger;
    private readonly Channel<byte[]> _audio;
    private readonly Channel<FluxTurnInfo> _turns = Channel.CreateUnbounded<FluxTurnInfo>();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _keytermGate = new();
    private IReadOnlyList<string> _keyterms;   // what Flux holds, or will when the pending message is sent
    private string? _pendingConfigure;
    private IFluxSocket? _socket;
    private Task _sender = Task.CompletedTask;
    private Task _receiver = Task.CompletedTask;
    private long _dropped;
    private int _disposed;

    public FluxStream(IFluxSocketFactory sockets, IOptions<DeepgramOptions> options, AudioFormat format, string tag, ILogger<FluxStream> logger)
    {
        _sockets = sockets;
        _options = options.Value;
        _format = format;
        _tag = tag;
        _logger = logger;
        _keyterms = FluxProtocol.Keyterms(_options.Stt.Keyterms);   // the ones in the connection address
        _audio = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(Math.Max(1, _options.Stt.AudioBufferFrames))
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            },
            _ => Interlocked.Increment(ref _dropped));
    }

    public ChannelReader<FluxTurnInfo> Turns => _turns.Reader;

    // Why the connection ended, or null while it is open or after a normal close
    public string? FailureReason { get; private set; }

    public long DroppedFrames => Interlocked.Read(ref _dropped);

    public async Task ConnectAsync(CancellationToken ct)
    {
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new VoiceServiceException(Service, "Deepgram:ApiKey missing: add it to appsettings.Development.json");

        var uri = FluxProtocol.BuildUri(_options.Stt, _format);
        var watch = Stopwatch.StartNew();
        var socket = _sockets.Create();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(_options.Stt.ConnectTimeoutMs);
            await socket.ConnectAsync(uri, key, connectCts.Token);
        }
        catch (Exception ex)
        {
            await socket.DisposeAsync();
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            var reason = ex is OperationCanceledException ? $"no connection within {_options.Stt.ConnectTimeoutMs} ms" : ex.Message;
            _logger.LogWarning("STT [{Tag}] could not connect to Flux: {Reason}", _tag, reason);
            throw new VoiceServiceException(Service, $"could not connect to Flux: {reason}");
        }

        _socket = socket;
        _logger.LogInformation("STT [{Tag}] Flux stream connected in {Ms} ms (model {Model}, {Format})",
            _tag, watch.ElapsedMilliseconds, _options.Stt.Model, _format);
        _sender = Task.Run(SendLoopAsync);
        _receiver = Task.Run(ReceiveLoopAsync);
    }

    // The caller's audio, as it arrives. Safe to call before ConnectAsync (it is held until the connection is up).
    public void SendAudio(byte[] audio) => _audio.Writer.TryWrite(audio);

    // Words the call's own data holds (project names, say) that Flux should listen for: sent with the settings' key terms, replacing the list Flux holds. The message goes out
    // from the audio loop (a WebSocket sends one message at a time) with the next audio; one not yet sent is replaced by this one. Safe to call before ConnectAsync.
    public void SetKeyterms(IEnumerable<string> learned)
    {
        var terms = FluxProtocol.Keyterms(_options.Stt.Keyterms, learned);
        lock (_keytermGate)
        {
            if (terms.SequenceEqual(_keyterms, StringComparer.OrdinalIgnoreCase))   // the terms are one set ignoring case (FluxProtocol.Keyterms): a change of case only is nothing to send
                return;
            _keyterms = terms;
            _pendingConfigure = FluxProtocol.ConfigureKeytermsMessage(terms);
        }
    }

    private async Task SendKeytermsAsync()
    {
        string? message;
        lock (_keytermGate)
        {
            message = _pendingConfigure;
            _pendingConfigure = null;
        }
        if (message is not null)
            await _socket!.SendTextAsync(message, _cts.Token);
    }

    private async Task SendLoopAsync()
    {
        var chunk = Math.Max(_format.BytesFor(_options.Stt.ChunkMs), _format.BytesPerSample);
        var pending = new MemoryStream();
        try
        {
            await foreach (var frame in _audio.Reader.ReadAllAsync(_cts.Token))
            {
                await SendKeytermsAsync();
                pending.Write(frame);
                if (pending.Length < chunk)
                    continue;
                await _socket!.SendAudioAsync(pending.ToArray(), _cts.Token);
                pending.SetLength(0);
            }
        }
        catch (OperationCanceledException)
        {
            // closing
        }
        catch (Exception ex)
        {
            Fail($"connection lost while sending audio: {ex.Message}");
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (await _socket!.ReceiveTextAsync(_cts.Token) is { } json)
            {
                switch (FluxProtocol.Parse(json))
                {
                    case FluxConnected c:
                        _logger.LogDebug("STT [{Tag}] Flux Connected request={RequestId}", _tag, c.RequestId);
                        break;
                    case FluxTurnInfo turn:
                        _turns.Writer.TryWrite(turn);
                        break;
                    case FluxConfigured configured:
                        _logger.LogInformation("STT [{Tag}] Flux now listens for {Count} key term(s) (their words are never logged)", _tag, configured.KeytermCount);
                        break;
                    case FluxProblem { Fatal: true } fatal:
                        Fail($"Flux error {fatal.Code}: {fatal.Description}");
                        return;
                    case FluxProblem warning:
                        _logger.LogWarning("STT [{Tag}] Flux warning {Code}: {Description}", _tag, warning.Code, warning.Description);
                        break;
                }
            }

            if (!_cts.IsCancellationRequested)
                Fail("Flux closed the connection");
        }
        catch (OperationCanceledException)
        {
            // closing
        }
        catch (Exception ex)
        {
            Fail($"connection lost: {ex.Message}");
        }
        finally
        {
            _turns.Writer.TryComplete();
        }
    }

    private void Fail(string reason)
    {
        if (_cts.IsCancellationRequested)
            return;
        FailureReason ??= reason;
        _logger.LogWarning("STT [{Tag}] {Reason}", _tag, reason);
        _turns.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        _audio.Writer.TryComplete();
        if (_socket is not null && FailureReason is null)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(1000);
                await _socket.SendTextAsync(FluxProtocol.CloseStreamMessage, closeCts.Token);
            }
            catch
            {
                // best effort: the connection may already be gone
            }
        }

        _cts.Cancel();
        try { await Task.WhenAll(_sender, _receiver); } catch { /* nothing left to report */ }
        if (_socket is not null)
        {
            try { await _socket.CloseAsync(CancellationToken.None); } catch { /* best effort */ }
            await _socket.DisposeAsync();
        }
        _turns.Writer.TryComplete();
        _cts.Dispose();

        if (DroppedFrames > 0)
            _logger.LogWarning("STT [{Tag}] {Dropped} audio frames were dropped because Flux fell behind", _tag, DroppedFrames);
    }
}
