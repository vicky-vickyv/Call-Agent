using IVRAgent.Application.Runtime;
using System.Diagnostics;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Diagnostics;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Speak;

public sealed record TtsResult(byte[] Audio, AudioFormat Format, string Model, long FirstByteMs, long TotalMs)
{
    public double Seconds => Format.SecondsOf(Audio.Length);
}

// Text to speech with Deepgram Aura over REST: POST /v1/speak?model=…&encoding=…&sample_rate=…&container=none
// returns raw audio in the asked format (mu-law 8 kHz for the phone: no conversion on the way to Twilio).
// FirstByteMs is when the first audio arrived: the part of the delay a caller would hear.
public sealed class AuraTts
{
    public const string Service = "Deepgram TTS";
    public static readonly Uri BaseAddress = new("https://api.deepgram.com/");

    private readonly HttpClient _http;
    private readonly DeepgramOptions _options;
    private readonly ILogger<AuraTts> _logger;

    public AuraTts(HttpClient http, IOptions<DeepgramOptions> options, ILogger<AuraTts> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    // Aura's supported combinations: mu-law at 8000 or 16000, linear16 at 8000-48000
    public static bool IsSupported(AudioFormat format) => format.Encoding switch
    {
        AudioEncoding.MuLaw    => format.SampleRate is 8000 or 16000,
        AudioEncoding.Linear16 => format.SampleRate is 8000 or 16000 or 24000 or 32000 or 48000,
        _                      => false,
    };

    public static string RequestPath(string model, AudioFormat format) =>
        $"v1/speak?model={Uri.EscapeDataString(model)}&encoding={format.WireName}&sample_rate={format.SampleRate}&container=none";

    public async Task<TtsResult> SpeakAsync(string text, AudioFormat format, string tag, CancellationToken ct = default)
    {
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new VoiceServiceException(Service, "Deepgram:ApiKey missing: add it to appsettings.Development.json");
        if (string.IsNullOrWhiteSpace(text))
            throw new VoiceServiceException(Service, "no text to speak");
        if (text.Length > _options.Tts.MaxChars)
            throw new VoiceServiceException(Service, $"text is {text.Length} characters; Aura takes at most {_options.Tts.MaxChars}");
        if (!IsSupported(format))
            throw new VoiceServiceException(Service, $"Aura cannot produce {format}");

        var model = _options.Tts.Model;
        using var request = new HttpRequestMessage(HttpMethod.Post, RequestPath(model, format))
        {
            Content = JsonContent.Create(new { text }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", key);

        _logger.LogDebug("TTS [{Tag}] request model={Model} format={Format} chars={Chars} text=\"{Text}\"",
            tag, model, format, text.Length, text);
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                var reason = ServicePing.Redact(ServicePing.ErrorMessage(body), key) ?? response.StatusCode.ToString();
                _logger.LogWarning("TTS [{Tag}] FAILED {Status} in {Ms} ms: {Reason}", tag, (int)response.StatusCode, watch.ElapsedMilliseconds, reason);
                throw new VoiceServiceException(Service, reason, (int)response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var audio = new MemoryStream();
            var buffer = new byte[8192];
            long firstByteMs = -1;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (firstByteMs < 0)
                    firstByteMs = watch.ElapsedMilliseconds;
                audio.Write(buffer, 0, read);
            }

            var result = new TtsResult(audio.ToArray(), format, model, Math.Max(firstByteMs, 0), watch.ElapsedMilliseconds);
            if (result.Audio.Length == 0)
                throw new VoiceServiceException(Service, "Aura answered with no audio", (int)response.StatusCode);

            _logger.LogInformation("TTS [{Tag}] ok: first audio in {FirstMs} ms, done in {TotalMs} ms, {Seconds:0.00} s of {Format} audio ({Bytes} bytes)",
                tag, result.FirstByteMs, result.TotalMs, result.Seconds, format, result.Audio.Length);
            return result;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("TTS [{Tag}] FAILED: timed out after {Ms} ms", tag, watch.ElapsedMilliseconds);
            throw new VoiceServiceException(Service, $"timed out after {_http.Timeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("TTS [{Tag}] FAILED: {Error}", tag, ex.Message);
            throw new VoiceServiceException(Service, $"could not reach {_http.BaseAddress?.Host}: {ex.Message}");
        }
    }
}
