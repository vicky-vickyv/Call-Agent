using System.Diagnostics;
using System.Net.WebSockets;
using Microsoft.Extensions.Options;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Listen;

public sealed record SttTurn(int Index, string Transcript, double? Confidence, long AtMs);

public sealed record SttResult(
    string Transcript,
    double? Confidence,
    bool EndedByFlux,               // false: Flux never sent EndOfTurn, the text is its last Update
    IReadOnlyList<SttTurn> Turns,
    string? RequestId,
    double AudioSeconds,
    long ConnectMs,
    long? FirstWordsMs,             // first audio sent -> first words back
    long? EndOfTurnAfterSpeechMs,   // speech finished -> Flux said the turn is over (what a caller waits for)
    long TotalMs,
    int Events);

// Speech to text with Deepgram Flux, the streaming model calls will use. One clip per connection:
// the audio is sent in 80 ms pieces at real-time speed (as a phone line delivers it), followed by a
// short silence so Flux can end the turn by itself, then CloseStream. Every EndOfTurn is collected.
public sealed class FluxStt
{
    public const string Service = "Deepgram STT";

    private readonly IFluxSocketFactory _sockets;
    private readonly DeepgramOptions _options;
    private readonly ILogger<FluxStt> _logger;

    public FluxStt(IFluxSocketFactory sockets, IOptions<DeepgramOptions> options, ILogger<FluxStt> logger)
    {
        _sockets = sockets;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<SttResult> TranscribeAsync(byte[] audio, AudioFormat format, string tag, CancellationToken ct = default)
    {
        var options = _options.Stt;
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new VoiceServiceException(Service, "Deepgram:ApiKey missing: add it to appsettings.Development.json");
        var seconds = format.SecondsOf(audio.Length);
        if (seconds <= 0)
            throw new VoiceServiceException(Service, "no audio to transcribe");
        if (seconds > options.MaxSeconds)
            throw new VoiceServiceException(Service, $"clip is {seconds:0.0} s; the test takes at most {options.MaxSeconds} s");

        var uri = FluxProtocol.BuildUri(options, format);
        _logger.LogDebug("STT [{Tag}] connecting {Url}", tag, uri);
        await using var socket = _sockets.Create();
        var watch = Stopwatch.StartNew();

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(options.ConnectTimeoutMs);
            try
            {
                await socket.ConnectAsync(uri, key, connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("STT [{Tag}] FAILED: no connection within {Ms} ms", tag, options.ConnectTimeoutMs);
                throw new VoiceServiceException(Service, $"could not connect to Flux within {options.ConnectTimeoutMs} ms");
            }
            catch (WebSocketException ex)
            {
                // A rejected key shows up here as "The server returned status code '401'"
                _logger.LogWarning("STT [{Tag}] FAILED to connect: {Error}", tag, ex.Message);
                throw new VoiceServiceException(Service, $"Flux refused the connection: {ex.Message}");
            }
        }
        var connectMs = watch.ElapsedMilliseconds;
        _logger.LogInformation("STT [{Tag}] connected to Flux in {Ms} ms (model {Model}, {Format}, {Seconds:0.00} s of audio)",
            tag, connectMs, options.Model, format, seconds);

        var heard = new Heard(watch.ElapsedMilliseconds);
        using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiving = ReceiveAsync(socket, heard, watch, tag, receiveCts.Token);

        long speechEndMs = -1;
        string? sendError = null;
        try
        {
            speechEndMs = await SendAsync(socket, audio, format, options, watch, ct);
            await socket.SendTextAsync(FluxProtocol.CloseStreamMessage, ct);
            _logger.LogDebug("STT [{Tag}] all audio sent at +{Ms} ms, CloseStream sent", tag, watch.ElapsedMilliseconds);
        }
        catch (WebSocketException ex)
        {
            sendError = ex.Message;   // usually Flux closed after an Error; the reason arrives on the receive side
        }

        receiveCts.CancelAfter(options.FinalTimeoutMs);
        try
        {
            await receiving;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("STT [{Tag}] Flux did not close within {Ms} ms after the audio; using what arrived", tag, options.FinalTimeoutMs);
        }
        catch (WebSocketException ex)
        {
            _logger.LogWarning("STT [{Tag}] Flux connection dropped while receiving: {Error}; using what arrived", tag, ex.Message);
        }

        if (heard.Fatal is { } fatal)
        {
            _logger.LogWarning("STT [{Tag}] FAILED: Flux error {Code}: {Description}", tag, fatal.Code, fatal.Description);
            throw new VoiceServiceException(Service, $"Flux error {fatal.Code}: {fatal.Description}");
        }
        if (sendError is not null)
        {
            _logger.LogWarning("STT [{Tag}] FAILED: connection lost while sending audio: {Error}", tag, sendError);
            throw new VoiceServiceException(Service, $"connection lost while sending audio: {sendError}");
        }

        var endedByFlux = heard.Turns.Count > 0;
        var transcript = endedByFlux ? string.Join(" ", heard.Turns.Select(t => t.Transcript).Where(t => t.Length > 0)) : heard.LastUpdate;
        var confidences = heard.Turns.Where(t => t.Confidence is not null).Select(t => t.Confidence!.Value).ToList();
        long? eotAfterSpeech = endedByFlux && speechEndMs >= 0 && heard.Turns[^1].AtMs >= speechEndMs
            ? heard.Turns[^1].AtMs - speechEndMs
            : null;

        var result = new SttResult(
            transcript, confidences.Count > 0 ? Math.Round(confidences.Average(), 4) : null, endedByFlux, heard.Turns,
            heard.RequestId, Math.Round(seconds, 2), connectMs, heard.FirstWordsMs, eotAfterSpeech, watch.ElapsedMilliseconds, heard.Events);

        if (transcript.Length == 0)
            _logger.LogWarning("STT [{Tag}] heard no words in {Seconds:0.00} s of audio ({Events} events)", tag, seconds, heard.Events);
        else
            _logger.LogInformation(
                "STT [{Tag}] ok: \"{Transcript}\" confidence={Confidence} turns={Turns} endedByFlux={Ended} firstWords={First} ms endOfTurnAfterSpeech={Eot} ms total={Total} ms request={RequestId}",
                tag, transcript, result.Confidence, heard.Turns.Count, endedByFlux, result.FirstWordsMs, eotAfterSpeech, result.TotalMs, heard.RequestId);
        return result;
    }

    // Sends the speech, then the trailing silence, in ChunkMs pieces; returns when the speech part ended (ms)
    private static async Task<long> SendAsync(IFluxSocket socket, byte[] speech, AudioFormat format,
        FluxSttOptions options, Stopwatch watch, CancellationToken ct)
    {
        var all = new byte[speech.Length + format.BytesFor(options.TrailingSilenceMs)];
        speech.CopyTo(all, 0);
        format.Silence(all.Length - speech.Length).CopyTo(all, speech.Length);

        var chunk = Math.Max(format.BytesFor(options.ChunkMs), format.BytesPerSample);
        var start = watch.ElapsedMilliseconds;
        long speechEndMs = -1;

        for (int offset = 0, n = 0; offset < all.Length; offset += chunk, n++)
        {
            if (speechEndMs < 0 && offset >= speech.Length)
                speechEndMs = watch.ElapsedMilliseconds;
            if (options.PaceRealTime)
            {
                var wait = start + (long)n * options.ChunkMs - watch.ElapsedMilliseconds;
                if (wait > 0)
                    await Task.Delay((int)wait, ct);
            }
            await socket.SendAudioAsync(all.AsMemory(offset, Math.Min(chunk, all.Length - offset)), ct);
        }

        if (speechEndMs < 0)
            speechEndMs = watch.ElapsedMilliseconds;
        return speechEndMs;
    }

    private async Task ReceiveAsync(IFluxSocket socket, Heard heard, Stopwatch watch, string tag, CancellationToken ct)
    {
        while (await socket.ReceiveTextAsync(ct) is { } json)
        {
            heard.Events++;
            switch (FluxProtocol.Parse(json))
            {
                case FluxConnected c:
                    heard.RequestId = c.RequestId;
                    _logger.LogDebug("STT [{Tag}] Flux Connected request={RequestId}", tag, c.RequestId);
                    break;

                case FluxTurnInfo t:
                    if (t.Transcript.Length > 0)
                    {
                        heard.FirstWordsMs ??= watch.ElapsedMilliseconds - heard.AudioStartMs;
                        heard.LastUpdate = t.Transcript;
                    }
                    if (t.Event == FluxEvent.EndOfTurn)
                    {
                        heard.Turns.Add(new SttTurn(t.TurnIndex, t.Transcript, t.Confidence, watch.ElapsedMilliseconds));
                        _logger.LogInformation("STT [{Tag}] EndOfTurn #{Index} at +{Ms} ms: \"{Transcript}\" confidence={Confidence} eotConfidence={Eot}",
                            tag, t.TurnIndex, watch.ElapsedMilliseconds, t.Transcript, t.Confidence, t.EndOfTurnConfidence);
                    }
                    else if (t.Event != FluxEvent.Update)
                    {
                        _logger.LogDebug("STT [{Tag}] {Event} #{Index} at +{Ms} ms: \"{Transcript}\"",
                            tag, t.Event, t.TurnIndex, watch.ElapsedMilliseconds, t.Transcript);
                    }
                    break;

                case FluxProblem { Fatal: true } p:
                    heard.Fatal = p;
                    return;

                case FluxProblem p:
                    _logger.LogWarning("STT [{Tag}] Flux warning {Code}: {Description}", tag, p.Code, p.Description);
                    break;

                case FluxUnknown u:
                    _logger.LogDebug("STT [{Tag}] Flux sent an unknown message type {Type}", tag, u.Type ?? "(unreadable)");
                    break;
            }
        }
    }

    // What the receive task collected; read only after that task has finished.
    private sealed class Heard(long audioStartMs)
    {
        public long AudioStartMs { get; } = audioStartMs;
        public List<SttTurn> Turns { get; } = [];
        public string LastUpdate { get; set; } = "";
        public long? FirstWordsMs { get; set; }
        public string? RequestId { get; set; }
        public FluxProblem? Fatal { get; set; }
        public int Events { get; set; }
    }
}
