using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IVRAgent.Application.Diagnostics;

// The result of one ping: did the service accept our key, how long it took, and a plain-words detail.
public sealed record PingResult(string Service, bool Ok, int? Status, long Ms, string Detail);

// Shared by DeepgramPing and OpenAiPing: sends one request, times it, and turns every outcome (missing key,
// rejected key, timeout, no network) into a PingResult plus one PING line in the daily log. Never logs the key.
public static partial class ServicePing
{
    public static async Task<PingResult> RunAsync(
        string service, HttpClient http, HttpRequestMessage request, string? key,
        Func<string, string> okDetail, Func<HttpStatusCode, string?>? explain, ILogger logger, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            return Log(logger, new PingResult(service, false, null, 0,
                "key missing: add it to appsettings.Development.json"));

        logger.LogDebug("PING {Service} {Method} {Url}", service, request.Method, new Uri(http.BaseAddress!, request.RequestUri!));
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var ms = watch.ElapsedMilliseconds;
            var status = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
                return Log(logger, new PingResult(service, true, status, ms, okDetail(body)));

            var reason = explain?.Invoke(response.StatusCode) ?? response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "key rejected: check the key in appsettings.Development.json",
                HttpStatusCode.Forbidden    => "key has no permission for this call",
                HttpStatusCode.TooManyRequests => "rate limited or out of credit",
                _ => $"unexpected answer {response.StatusCode}",
            };
            var message = Redact(ErrorMessage(body), key);
            return Log(logger, new PingResult(service, false, status, ms,
                message is null ? reason : $"{reason} ({message})"));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Log(logger, new PingResult(service, false, null, watch.ElapsedMilliseconds,
                $"timed out after {http.Timeout.TotalSeconds:0} s"));
        }
        catch (HttpRequestException ex)
        {
            return Log(logger, new PingResult(service, false, null, watch.ElapsedMilliseconds,
                $"could not reach {http.BaseAddress?.Host}: {Redact(ex.Message, key)}"));
        }
    }

    public static PingResult Log(ILogger logger, PingResult r)
    {
        if (r.Ok)
            logger.LogInformation("PING {Service} ok {Status} in {Ms} ms: {Detail}", r.Service, r.Status, r.Ms, r.Detail);
        else
            logger.LogWarning("PING {Service} FAILED {Status} in {Ms} ms: {Detail}", r.Service, r.Status?.ToString() ?? "-", r.Ms, r.Detail);
        return r;
    }

    // The error text the service sent back: OpenAI {"error":{"message":…}}, Deepgram {"err_msg":…},
    // Twilio {"code":20003,"message":…}.
    public static string? ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message))
            {
                // OpenAI says what KIND of 429 it is: insufficient_quota / credit_balance_exhausted (no credit) or rate_limit_exceeded (too fast)
                var kind = string.Join(" / ", new[] { "type", "code" }
                    .Select(name => error.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
                    .Where(text => !string.IsNullOrWhiteSpace(text)));
                return kind.Length == 0 ? message.GetString() : $"{message.GetString()} [{kind}]";
            }
            if (root.TryGetProperty("err_msg", out var errMsg))
                return errMsg.GetString();
            if (root.TryGetProperty("message", out var twilioMessage) && twilioMessage.ValueKind == JsonValueKind.String)
                return root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
                    ? $"{twilioMessage.GetString()} (Twilio error {code.GetRawText()})"
                    : twilioMessage.GetString();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Services sometimes quote part of the key back ("Incorrect API key provided: sk-proj-****abcd").
    public static string? Redact(string? text, string key)
    {
        if (text is null)
            return null;
        return KeyLike().Replace(text.Replace(key, "<key>"), "<key>");
    }

    [GeneratedRegex(@"sk-[A-Za-z0-9_\-\*]{4,}")]
    private static partial Regex KeyLike();
}
