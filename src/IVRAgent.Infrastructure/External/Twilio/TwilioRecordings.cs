using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Diagnostics;
using IVRAgent.Application.Options;

namespace IVRAgent.Infrastructure.External.Twilio;

// Twilio's REST API for the recordings of our own account (Twilio:AccountSid, with Twilio:AuthToken, or the web phone's API key):
//   GET    /2010-04-01/Accounts/{AccountSid}/Recordings/{RecordingSid}.wav?RequestedChannels=2   the file, both sides apart (400 when Twilio only has it mixed: then 1)
//   DELETE /2010-04-01/Accounts/{AccountSid}/Recordings/{RecordingSid}.json                       Twilio's copy gone (404: it already was)
// The address is always built here from the recording's id: a link from a message is never followed with our credentials. A 302 to Twilio's storage drops the credentials.
public sealed class TwilioRecordings : ITwilioRecordings
{
    public static readonly Uri BaseAddress = new("https://api.twilio.com/");

    private readonly HttpClient _http;
    private readonly TwilioOptions _options;
    private readonly ILogger<TwilioRecordings> _logger;

    public TwilioRecordings(HttpClient http, IOptions<TwilioOptions> options, ILogger<TwilioRecordings> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public bool Ready => Credentials() is not null;

    public async Task<TwilioRecordingFile?> DownloadAsync(string recordingSid, string tag, CancellationToken ct)
    {
        foreach (var channels in new[] { 2, 1 })
        {
            using var request = Request(HttpMethod.Get, recordingSid, $".wav?RequestedChannels={channels}");
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;   // not finished yet (or not there): the caller decides how long to wait
            if (response.StatusCode == HttpStatusCode.BadRequest && channels == 2)
            {
                _logger.LogInformation("TWILIO [{Tag}] the recording ...{Rec} is not there on two channels: fetching it mixed", tag, Tail(recordingSid));
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw Failure("the download", response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            return new TwilioRecordingFile(await response.Content.ReadAsByteArrayAsync(ct), channels);
        }
        return null;
    }

    public async Task<bool> DeleteAsync(string recordingSid, string tag, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Delete, recordingSid, ".json");
        using var response = await _http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            return true;
        throw Failure("deleting Twilio's copy", response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private HttpRequestMessage Request(HttpMethod method, string recordingSid, string suffix)
    {
        var (account, user, secret) = Credentials() ?? throw new VoiceServiceException("Twilio", "Twilio:AccountSid with Twilio:AuthToken (or Twilio:ApiKeySid and Twilio:ApiKeySecret) is missing");
        if (!IsRecordingSid(recordingSid))
            throw new ArgumentException("not a Twilio recording id", nameof(recordingSid));
        var request = new HttpRequestMessage(method, $"2010-04-01/Accounts/{Uri.EscapeDataString(account)}/Recordings/{recordingSid}{suffix}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}")));
        return request;
    }

    // The account, and who signs in: the account with its token, or else the web phone's API key
    private (string Account, string User, string Secret)? Credentials()
    {
        var account = _options.AccountSid?.Trim();
        if (string.IsNullOrEmpty(account))
            return null;
        if (_options.AuthToken?.Trim() is { Length: > 0 } token)
            return (account, account, token);
        if (_options.ApiKeySid?.Trim() is { Length: > 0 } key && _options.ApiKeySecret?.Trim() is { Length: > 0 } keySecret)
            return (account, key, keySecret);
        return null;
    }

    private VoiceServiceException Failure(string what, HttpStatusCode status, string body)
    {
        var reason = ServicePing.ErrorMessage(body);
        foreach (var secret in new[] { _options.AuthToken, _options.ApiKeySecret })
            if (secret?.Trim() is { Length: > 0 } s)
                reason = ServicePing.Redact(reason, s);
        return new VoiceServiceException("Twilio", $"{what} failed: {reason ?? status.ToString()}", (int)status);
    }

    private static bool IsRecordingSid(string? sid) =>
        sid is { Length: 34 } && sid.StartsWith("RE", StringComparison.Ordinal) && sid.Skip(2).All(char.IsAsciiHexDigit);

    private static string Tail(string sid) => sid.Length <= 6 ? sid : sid[^6..];
}
