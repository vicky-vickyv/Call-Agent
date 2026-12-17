using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Diagnostics;
using IVRAgent.Application.Options;

namespace IVRAgent.Infrastructure.External.Twilio;

// Twilio's REST API for the call records of our own account (read only, no charge for reading):
//   GET /2010-04-01/Accounts/{AccountSid}/Calls/{CallSid}.json                      status, price and price_unit of the call
//   GET /2010-04-01/Accounts/{AccountSid}/Calls.json?ParentCallSid={CallSid}        the calls made from it (the leg to a person when the call is passed on)
// The address is always built here from the call's id. Twilio's price is negative (a charge) and null until it has been worked out.
public sealed class TwilioCalls : ITwilioCalls
{
    private readonly HttpClient _http;
    private readonly TwilioOptions _options;

    public TwilioCalls(HttpClient http, IOptions<TwilioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    public bool Ready => TwilioAuth.Credentials(_options) is not null;

    public async Task<TwilioCallsPrice?> PriceAsync(IReadOnlyList<string> callSids, string tag, CancellationToken ct)
    {
        var c = TwilioAuth.Credentials(_options) ?? throw new VoiceServiceException("Twilio", "Twilio:AccountSid with Twilio:AuthToken (or Twilio:ApiKeySid and Twilio:ApiKeySecret) is missing");
        var root = $"2010-04-01/Accounts/{Uri.EscapeDataString(c.Account)}/Calls";
        var prices = new Dictionary<string, decimal>();   // by call id: a call that is also a child of another is counted once
        foreach (var sid in callSids.Distinct())
        {
            if (!IsCallSid(sid))
                throw new ArgumentException("not a Twilio call id", nameof(callSids));
            using var own = JsonDocument.Parse(await GetAsync(c, $"{root}/{sid}.json", ct));
            if (!IsFinished(own.RootElement) || PriceOf(own.RootElement) is not { } price)
                return null;
            prices[sid] = price;
            using var children = JsonDocument.Parse(await GetAsync(c, $"{root}.json?ParentCallSid={sid}&PageSize=50", ct));
            if (children.RootElement.TryGetProperty("calls", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var child in list.EnumerateArray())
                {
                    if (!IsFinished(child) || PriceOf(child) is not { } childPrice)
                        return null;
                    prices[child.TryGetProperty("sid", out var id) && id.GetString() is { Length: > 0 } childSid ? childSid : $"{sid}/{prices.Count}"] = childPrice;
                }
        }
        return new TwilioCallsPrice(prices.Values.Sum(), prices.Count);
    }

    private async Task<string> GetAsync((string Account, string User, string Secret) c, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = TwilioAuth.Header(c);
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode)
            return body;
        var reason = ServicePing.ErrorMessage(body);
        foreach (var secret in new[] { _options.AuthToken, _options.ApiKeySecret })
            if (secret?.Trim() is { Length: > 0 } s)
                reason = ServicePing.Redact(reason, s);
        throw new VoiceServiceException("Twilio", $"reading a call failed: {reason ?? response.StatusCode.ToString()}", (int)response.StatusCode);
    }

    // a call that is still going on, or ringing, has no final price
    private static bool IsFinished(JsonElement call) =>
        call.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is "completed" or "busy" or "no-answer" or "failed" or "canceled";

    // The charge in dollars as a positive number; null while Twilio has not priced the call or prices it in another currency
    private static decimal? PriceOf(JsonElement call)
    {
        if (!call.TryGetProperty("price", out var p) || p.ValueKind != JsonValueKind.String)
            return null;
        if (call.TryGetProperty("price_unit", out var u) && u.GetString() is { Length: > 0 } unit && !unit.Equals("USD", StringComparison.OrdinalIgnoreCase))
            return null;
        return decimal.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var price) ? Math.Abs(price) : null;
    }

    private static bool IsCallSid(string? sid) =>
        sid is { Length: 34 } && sid.StartsWith("CA", StringComparison.Ordinal) && sid.Skip(2).All(char.IsAsciiHexDigit);
}
