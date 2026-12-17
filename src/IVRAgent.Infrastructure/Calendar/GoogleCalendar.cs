using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IVRAgent.Application.Options;

namespace IVRAgent.Infrastructure.Calendar;

// Google Calendar over its REST API, signed in as a service account (a key file; no consent screen, no expiring token of a person). No package: the sign-in is one signed
// request (the "JWT bearer" flow, RS256 with the key's own private key) and the calendar is three calls (freeBusy, insert, delete).
//
// The calendar must be shared with the service account with the right to MAKE CHANGES ("Make changes and see all event details": the lighter "Make changes (see private
// events as free/busy)" can read but is refused when an event is created: seen on the first try). A service account cannot invite the caller, so no invitation is sent.
// Nothing secret reaches a log or a result: not the key, not a token; an error is Google's own short message.
public sealed class GoogleCalendar : ICalendar
{
    public const string Service = "Google Calendar";
    public static readonly Uri BaseAddress = new("https://www.googleapis.com/");

    private const string Scope = "https://www.googleapis.com/auth/calendar";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";

    private readonly HttpClient _http;
    private readonly CalendarOptions _options;
    private readonly ILogger<GoogleCalendar> _logger;
    private readonly TimeProvider _clock;
    private static readonly JsonSerializerOptions NoNulls = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private ServiceAccountKey? _key;
    private string? _token;
    private DateTimeOffset _tokenUntil;

    public GoogleCalendar(HttpClient http, IOptions<AgentOptions> options, ILogger<GoogleCalendar> logger, TimeProvider? clock = null)
    {
        _http = http;
        _options = options.Value.Calendar;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public bool Ready => _options.Enabled && !string.IsNullOrWhiteSpace(_options.CalendarId) && !string.IsNullOrWhiteSpace(_options.KeyFile);

    // The id an event gets for a meeting: Google takes only the characters 0-9 and a-v in an id someone else chooses, so the meeting's reference is hashed to hex. The same
    // meeting is always the same event, so a retry after a lost answer cannot make a second one.
    public static string EventIdFor(string meetingRef) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(meetingRef ?? ""))).ToLowerInvariant()[..32];

    public async Task<FreeBusyResult> FreeBusyAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { timeMin = from.ToString("O", CultureInfo.InvariantCulture), timeMax = to.ToString("O", CultureInfo.InvariantCulture), items = new[] { new { id = _options.CalendarId } } });
        var (status, json, problem) = await SendAsync(HttpMethod.Post, "calendar/v3/freeBusy", body, ct);
        if (problem is not null)
            return FreeBusyResult.Failed(problem.Error!, problem.Retry);
        if (status != HttpStatusCode.OK)
            return FreeBusyResult.Failed(ErrorOf(status, json), IsTransient(status));

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("calendars", out var calendars) || !calendars.TryGetProperty(_options.CalendarId, out var calendar))
                return FreeBusyResult.Failed("the answer has no entry for the calendar", retry: false);
            if (calendar.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                return FreeBusyResult.Failed("the calendar cannot be read: " + (errors[0].TryGetProperty("reason", out var reason) ? reason.GetString() : "unknown"), retry: false);
            var busy = new List<BusyInterval>();
            if (calendar.TryGetProperty("busy", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    busy.Add(new BusyInterval(DateTimeOffset.Parse(item.GetProperty("start").GetString()!, CultureInfo.InvariantCulture), DateTimeOffset.Parse(item.GetProperty("end").GetString()!, CultureInfo.InvariantCulture)));
            return new FreeBusyResult(true, busy, null, false);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return FreeBusyResult.Failed("the answer could not be read", retry: false);
        }
    }

    public async Task<CalendarEventResult> CreateEventAsync(CalendarEventRequest request, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            id = request.EventId,
            summary = request.Title,
            description = request.Description,
            start = new { dateTime = request.Start.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture), timeZone = request.TimeZone },
            end = new { dateTime = request.End.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture), timeZone = request.TimeZone },
            extendedProperties = new { @private = new { meetingRef = request.MeetingRef } },
        }, NoNulls);
        var path = $"calendar/v3/calendars/{Uri.EscapeDataString(_options.CalendarId)}/events";
        var (status, json, problem) = await SendAsync(HttpMethod.Post, path, body, ct);
        if (problem is not null)
            return new CalendarEventResult(false, null, null, problem.Error, problem.Retry);

        if (status == HttpStatusCode.Conflict)
        {
            // the id exists: this very meeting was created before and the answer was lost. Read the event it is.
            _logger.LogInformation("CALENDAR event {EventId} exists already: it is the same meeting, read back", request.EventId);
            var (getStatus, getJson, getProblem) = await SendAsync(HttpMethod.Get, path + "/" + Uri.EscapeDataString(request.EventId), null, ct);
            if (getProblem is not null)
                return new CalendarEventResult(false, null, null, getProblem.Error, getProblem.Retry);
            if (getStatus != HttpStatusCode.OK)
                return new CalendarEventResult(false, null, null, ErrorOf(getStatus, getJson), IsTransient(getStatus));
            // seen on the first real try: a deleted event stays as "cancelled" and its id cannot be used again (a new try with it is a 409 again)
            if (StatusOf(getJson) == "cancelled")
                return new CalendarEventResult(false, null, null, "the event was cancelled earlier and its id cannot be used again", Retry: false);
            return EventOf(getJson, request.EventId);
        }
        return status == HttpStatusCode.OK
            ? EventOf(json, request.EventId)
            : new CalendarEventResult(false, null, null, ErrorOf(status, json), IsTransient(status));
    }

    public async Task<CalendarResult> DeleteEventAsync(string eventId, CancellationToken ct)
    {
        var path = $"calendar/v3/calendars/{Uri.EscapeDataString(_options.CalendarId)}/events/{Uri.EscapeDataString(eventId)}";
        var (status, json, problem) = await SendAsync(HttpMethod.Delete, path, null, ct);
        if (problem is not null)
            return new CalendarResult(false, problem.Error, problem.Retry);
        return status is HttpStatusCode.NoContent or HttpStatusCode.OK or HttpStatusCode.NotFound or HttpStatusCode.Gone
            ? new CalendarResult(true)
            : new CalendarResult(false, ErrorOf(status, json), IsTransient(status));
    }

    private static string? StatusOf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CalendarEventResult EventOf(string json, string fallbackId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var i) ? i.GetString() : null;
            var url = root.TryGetProperty("htmlLink", out var h) ? h.GetString() : null;
            return new CalendarEventResult(true, id ?? fallbackId, url, null, false);
        }
        catch (JsonException)
        {
            return new CalendarEventResult(true, fallbackId, null, null, false);   // it was created: the answer was only unreadable
        }
    }

    private sealed record Problem(string Error, bool Retry);

    // One authorised request. A problem before an answer (no key, no token, no connection) comes back as the third value; any answer of Google's as the first two.
    private async Task<(HttpStatusCode Status, string Body, Problem? Problem)> SendAsync(HttpMethod method, string path, string? body, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
            var (token, problem) = await TokenAsync(timeout.Token);
            if (token is null)
                return (default, "", problem);

            using var message = new HttpRequestMessage(method, new Uri(BaseAddress, path));
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                message.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(message, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                ForgetToken();   // expired or revoked: the next request signs in again
            return (response.StatusCode, text, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return (default, "", new Problem(ex is OperationCanceledException ? "the calendar did not answer in time" : "the calendar could not be reached", Retry: true));
        }
    }

    private void ForgetToken()
    {
        _token = null;
        _tokenUntil = default;
    }

    private async Task<(string? Token, Problem? Problem)> TokenAsync(CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            var now = _clock.GetUtcNow();
            if (_token is not null && now < _tokenUntil - TimeSpan.FromMinutes(2))
                return (_token, null);

            if (_key is null)
            {
                var (key, error) = ReadKey(_options.KeyFile);
                if (key is null)
                    return (null, new Problem(error!, Retry: false));
                _key = key;
            }

            var assertion = Assertion(_key, now);
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = assertion,
                }),
            };
            using var response = await _http.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return (null, new Problem("the sign-in was refused: " + ErrorOf(response.StatusCode, json), IsTransient(response.StatusCode)));

            using var doc = JsonDocument.Parse(json);
            _token = doc.RootElement.GetProperty("access_token").GetString();
            var seconds = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3000;
            _tokenUntil = now + TimeSpan.FromSeconds(seconds);
            return (_token, null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, new Problem("the sign-in answer could not be read", Retry: true));
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    // The signed request for a token: {iss, scope, aud, iat, exp} signed RS256 with the key's private key
    public static string Assertion(ServiceAccountKey key, DateTimeOffset now)
    {
        string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = B64(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));
        var claims = B64(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = key.ClientEmail,
            scope = Scope,
            aud = TokenUrl,
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(50).ToUnixTimeSeconds(),
        }));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.PrivateKey);
        var signature = rsa.SignData(Encoding.UTF8.GetBytes(header + "." + claims), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + claims + "." + B64(signature);
    }

    public sealed record ServiceAccountKey(string ClientEmail, string PrivateKey);

    // The key file's two values we need. The error names the problem, never the file's content.
    public static (ServiceAccountKey? Key, string? Error) ReadKey(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return (null, "the key file is not there (Agent:Calendar:KeyFile)");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "service_account")
                return (null, "the key file is not a service account key");
            var email = root.TryGetProperty("client_email", out var e) ? e.GetString() : null;
            var pem = root.TryGetProperty("private_key", out var p) ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pem))
                return (null, "the key file has no client_email or private_key");
            return (new ServiceAccountKey(email, pem), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, "the key file cannot be read");
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
        || (int)status >= 500;

    // Google's own short message ("You need to have writer access to this calendar."), else the status
    private static string ErrorOf(HttpStatusCode status, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var error = doc.RootElement.TryGetProperty("error", out var e) ? e : default;
            var message = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m) ? m.GetString()
                : error.ValueKind == JsonValueKind.String ? error.GetString() : null;
            if (!string.IsNullOrWhiteSpace(message))
                return $"{(int)status}: {(message.Length <= 200 ? message : message[..200])}";
        }
        catch (JsonException)
        {
            // not Google's JSON
        }
        return $"unexpected answer {(int)status}";
    }
}
