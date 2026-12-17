using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Diagnostics;
using IVRAgent.Infrastructure.External.Twilio;

namespace IVRAgent.Infrastructure.Diagnostics;

// Step 5: checks the Twilio side with three free reads of the REST API (no call is placed):
//   GET /2010-04-01/Accounts/{sid}.json                               keys work, account active, Trial or Full
//   GET /2010-04-01/Accounts/{sid}/Balance.json                       credit left (informational)
//   GET /2010-04-01/Accounts/{sid}/IncomingPhoneNumbers.json?PhoneNumber=…
//        our number is on the account, can take voice calls, and its "A call comes in" and
//        "Call status changes" webhooks are exactly PublicUrl + /twiml/voice and /twilio/status, POST.
// Exact matters: Twilio signs the URL it calls, and our signature check rebuilds it from PublicUrl.
public sealed class TwilioPing
{
    public const string Service = "Twilio";
    public static readonly Uri BaseAddress = new("https://api.twilio.com/");

    private readonly HttpClient _http;
    private readonly TwilioOptions _options;
    private readonly IConfiguration _config;
    private readonly ILogger<TwilioPing> _logger;

    public TwilioPing(HttpClient http, IOptions<TwilioOptions> options, IConfiguration config, ILogger<TwilioPing> logger)
    {
        _http = http;
        _options = options.Value;
        _config = config;
        _logger = logger;
    }

    public async Task<PingResult> PingAsync(CancellationToken ct = default)
    {
        var sid = _options.AccountSid?.Trim();
        var token = _options.AuthToken?.Trim();
        if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(token))
            return ServicePing.Log(_logger, new PingResult(Service, false, null, 0,
                "Twilio:AccountSid or Twilio:AuthToken missing: add them to appsettings.Development.json"));

        var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{sid}:{token}")));
        var account = $"2010-04-01/Accounts/{Uri.EscapeDataString(sid)}";
        var problems = new List<string>();
        var notes = new List<string>();
        var watch = Stopwatch.StartNew();
        try
        {
            // 1. The account: proves the SID and token belong together
            var (status, body) = await GetAsync($"{account}.json", auth, ct);
            if (status != HttpStatusCode.OK)
            {
                var reason = status switch
                {
                    HttpStatusCode.Unauthorized => "Account SID or Auth Token rejected: check both in appsettings.Development.json",
                    HttpStatusCode.NotFound     => "Account SID not found: check Twilio:AccountSid",
                    _                           => $"unexpected answer {status}",
                };
                var message = ServicePing.Redact(ServicePing.ErrorMessage(body), token);
                return ServicePing.Log(_logger, new PingResult(Service, false, (int)status, watch.ElapsedMilliseconds,
                    message is null ? reason : $"{reason} ({message})"));
            }
            CheckAccount(body, problems, notes);

            // 2. Balance: nice to know, never a failure
            var (balanceStatus, balanceBody) = await GetAsync($"{account}/Balance.json", auth, ct);
            if (balanceStatus == HttpStatusCode.OK && Balance(balanceBody) is { } balance)
                notes.Add($"balance {balance}");
            else
                _logger.LogDebug("PING Twilio balance not available ({Status})", (int)balanceStatus);

            // 3. Our number and its webhooks
            var links = TwilioLinks.From(_config["PublicUrl"]);
            var number = _options.PhoneNumber?.Trim();
            if (string.IsNullOrEmpty(number))
                problems.Add("Twilio:PhoneNumber is not set (our Twilio number, in international format)");
            else
            {
                var (numberStatus, numberBody) = await GetAsync(
                    $"{account}/IncomingPhoneNumbers.json?PhoneNumber={Uri.EscapeDataString(number)}", auth, ct);
                if (numberStatus != HttpStatusCode.OK)
                    problems.Add($"could not read the number's settings ({(int)numberStatus})");
                else
                    CheckNumber(numberBody, number, links, problems, notes);
            }

            // 4. The web phone: optional until its three secrets are set
            var missing = _options.WebPhoneMissing().Where(n => n != "Twilio:AccountSid").ToList();
            if (missing.Count == 3)
                notes.Add("web phone not set up yet (Twilio:ApiKeySid, Twilio:ApiKeySecret, Twilio:TwimlAppSid)");
            else if (missing.Count > 0)
                problems.Add($"web phone half set up: {string.Join(", ", missing)} missing");
            else
            {
                var keySid = _options.ApiKeySid!.Trim();
                var keyAuth = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{keySid}:{_options.ApiKeySecret!.Trim()}")));
                var appSid = _options.TwimlAppSid!.Trim();
                var appPath = $"{account}/Applications/{Uri.EscapeDataString(appSid)}.json";

                // The key is tried on the TwiML App, which is what the web phone uses it for. Not on the Account
                // resource: Twilio does not let Standard keys read that, so a good key would look rejected.
                var (keyStatus, _) = await GetAsync(appPath, keyAuth, ct);
                if (keyStatus is not (HttpStatusCode.OK or HttpStatusCode.NotFound))   // 404 is the app's own problem, reported below
                    problems.Add(await ExplainRejectedKeyAsync(keySid, keyStatus, account, auth, ct));

                var (appStatus, appBody) = await GetAsync(appPath, auth, ct);
                if (appStatus == HttpStatusCode.NotFound)
                    problems.Add($"TwiML App {appSid} not found on this account: check Twilio:TwimlAppSid");
                else if (appStatus != HttpStatusCode.OK)
                    problems.Add($"could not read TwiML App {appSid} ({(int)appStatus})");
                else
                    CheckTwimlApp(appBody, links, keyStatus == HttpStatusCode.OK, problems, notes);
            }

            var ok = problems.Count == 0;
            var detail = ok ? string.Join("; ", notes) : $"{string.Join("; ", problems)} | {string.Join("; ", notes)}";
            return ServicePing.Log(_logger, new PingResult(Service, ok, 200, watch.ElapsedMilliseconds, detail));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ServicePing.Log(_logger, new PingResult(Service, false, null, watch.ElapsedMilliseconds,
                $"timed out after {_http.Timeout.TotalSeconds:0} s"));
        }
        catch (HttpRequestException ex)
        {
            return ServicePing.Log(_logger, new PingResult(Service, false, null, watch.ElapsedMilliseconds,
                $"could not reach {_http.BaseAddress?.Host}: {ex.Message}"));
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> GetAsync(string path, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = auth;
        _logger.LogDebug("PING Twilio GET {Path}", path);
        using var response = await _http.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    // {"status":"active","type":"Full","friendly_name":"My First Twilio Account"}
    public static void CheckAccount(string body, List<string> problems, List<string> notes)
    {
        using var doc = JsonDocument.Parse(body);
        var status = Text(doc.RootElement, "status") ?? "unknown";
        var type = Text(doc.RootElement, "type") ?? "unknown";
        notes.Add($"account \"{Text(doc.RootElement, "friendly_name")}\" {status} ({type})");

        if (status != "active")
            problems.Add($"the account is {status}, not active: check console.twilio.com");
        if (type == "Trial")
            notes.Add("trial account: calls reach only verified numbers and start with a trial message");
    }

    // {"balance":"100.00","currency":"USD"} -> "100.00 USD"
    public static string? Balance(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var amount = Text(doc.RootElement, "balance");
            return amount is null ? null : $"{amount} {Text(doc.RootElement, "currency")}".Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // {"incoming_phone_numbers":[{"phone_number":"+1…","voice_url":…,"voice_method":"POST",
    //   "status_callback":…,"status_callback_method":"POST","voice_fallback_url":…,"capabilities":{"voice":true}}]}
    public static void CheckNumber(string body, string number, TwilioLinks links, List<string> problems, List<string> notes)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("incoming_phone_numbers", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() == 0)
        {
            problems.Add($"{number} is not a number on this Twilio account: check Twilio:PhoneNumber");
            return;
        }

        var n = list[0];
        notes.Add($"number {Text(n, "phone_number") ?? number} found");
        if (n.TryGetProperty("capabilities", out var caps) && caps.TryGetProperty("voice", out var voice) && voice.ValueKind == JsonValueKind.False)
            problems.Add($"{number} cannot take voice calls");

        if (!links.Ok)
        {
            problems.Add(links.Problem!);
            return;
        }

        var before = problems.Count;
        Compare("\"A call comes in\" webhook", Text(n, "voice_url"), Text(n, "voice_method"), links.VoiceUrl!, problems);
        Compare("\"Call status changes\" webhook", Text(n, "status_callback"), Text(n, "status_callback_method"), links.StatusUrl!, problems);
        if (problems.Count == before)
            notes.Add($"webhooks point at {links.PublicUrl} (POST)");

        var fallback = Text(n, "voice_fallback_url");
        if (!string.IsNullOrEmpty(fallback))
            notes.Add(fallback == links.VoiceUrl
                ? "the backup (\"primary handler fails\") webhook is the same as the primary; it adds nothing and can be cleared"
                : $"backup webhook is {fallback}");
    }

    // Twilio answers 401 for a bad key and for a bad secret alike. The account itself can tell them apart:
    // it knows which keys it has (GET /Keys/{sid}.json with the Account SID and Auth Token; the secret is never shown).
    private async Task<string> ExplainRejectedKeyAsync(string keySid, HttpStatusCode keyStatus, string account,
        AuthenticationHeaderValue accountAuth, CancellationToken ct)
    {
        var head = $"web phone API key {keySid} rejected ({(int)keyStatus})";
        if (keyStatus == HttpStatusCode.Forbidden)
            return $"{head}: the key is valid but not allowed to read TwiML Apps. Create a Standard key (not Restricted)";
        if (keyStatus != HttpStatusCode.Unauthorized)
            return $"{head}: check Twilio:ApiKeySid and Twilio:ApiKeySecret";

        var (lookup, body) = await GetAsync($"{account}/Keys/{Uri.EscapeDataString(keySid)}.json", accountAuth, ct);
        if (lookup == HttpStatusCode.NotFound)
            return $"{head}: no such key in this Twilio account. It was created in another account, or deleted. Create it in the account that owns {_options.PhoneNumber ?? "the number"}";
        if (lookup == HttpStatusCode.OK)
        {
            var name = JsonDocument.Parse(body).RootElement.TryGetProperty("friendly_name", out var n) ? n.GetString() : null;
            return $"{head}: the key exists in this account (\"{name}\"), so Twilio:ApiKeySecret is not its secret. " +
                   "The secret is shown only once, when the key is created: create a new key and copy the secret from that page. " +
                   "Also check the key's Region is United States - Default";
        }
        return $"{head}: check Twilio:ApiKeySid and Twilio:ApiKeySecret";
    }

    // {"sid":"AP…","friendly_name":"Web phone","voice_url":…,"voice_method":"POST"}
    public static void CheckTwimlApp(string body, TwilioLinks links, bool keyOk, List<string> problems, List<string> notes)
    {
        using var doc = JsonDocument.Parse(body);
        if (!links.Ok)
            return;   // already reported with the number

        var before = problems.Count;
        Compare("TwiML App Voice URL", Text(doc.RootElement, "voice_url"), Text(doc.RootElement, "voice_method"), links.ClientUrl!, problems);
        if (problems.Count == before && keyOk)
            notes.Add($"web phone ready (API key OK, TwiML App \"{Text(doc.RootElement, "friendly_name")}\" -> {TwilioLinks.ClientPath})");
    }

    private static void Compare(string name, string? actual, string? method, string expected, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(actual))
            problems.Add($"{name} is empty in the Twilio console: set it to {expected}, HTTP POST");
        else if (actual.Trim() != expected)
            problems.Add($"{name} is {actual.Trim()} but must be exactly {expected}");
        else if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            problems.Add($"{name} uses HTTP {method ?? "?"}: set it to HTTP POST");
    }

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
