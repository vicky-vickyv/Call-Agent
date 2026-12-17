using System.Security.Cryptography;
using System.Text;

namespace IVRAgent.Infrastructure.External.Twilio;

// Twilio's request signature (X-Twilio-Signature), so only Twilio can drive our webhooks:
//   Base64( HMAC-SHA1( AuthToken, fullUrl + name1 + value1 + name2 + value2 … ) )
// where fullUrl is the exact URL Twilio called (with its query string) and the POST form fields are sorted
// by name (ordinal, case-sensitive). Our app sits behind a tunnel, so the URL is rebuilt from PublicUrl.
public static class TwilioSignature
{
    public static string Compute(string authToken, string url, IEnumerable<KeyValuePair<string, string>> form)
    {
        var data = new StringBuilder(url);
        foreach (var (name, value) in form.OrderBy(f => f.Key, StringComparer.Ordinal).ThenBy(f => f.Value, StringComparer.Ordinal))
            data.Append(name).Append(value);

        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(data.ToString())));
    }

    public static bool IsValid(string? authToken, string? signature, IEnumerable<string> candidateUrls,
        IReadOnlyCollection<KeyValuePair<string, string>> form)
    {
        if (string.IsNullOrEmpty(authToken) || string.IsNullOrEmpty(signature))
            return false;

        var given = Encoding.UTF8.GetBytes(signature);
        return candidateUrls.Any(url =>
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Compute(authToken, url, form)), given));
    }

    // Twilio signs the WebSocket handshake of <Stream url="wss://…"> over the address it was given, which
    // reaches us as wss:// or as https:// depending on the proxy in between; with or without the default port
    public static IReadOnlyList<string> WebSocketCandidateUrls(string publicUrl, string path)
    {
        var host = new Uri(publicUrl.TrimEnd('/') + path).Host;
        return [$"wss://{host}{path}", $"https://{host}{path}", $"wss://{host}:443{path}", $"https://{host}:443{path}"];
    }

    // Twilio may sign the URL with or without the default port (https://host/x or https://host:443/x)
    public static IReadOnlyList<string> CandidateUrls(string publicUrl, string pathAndQuery)
    {
        var plain = publicUrl.TrimEnd('/') + pathAndQuery;
        var uri = new Uri(plain);
        var withPort = $"{uri.Scheme}://{uri.Host}:{uri.Port}{uri.PathAndQuery}";
        return plain == withPort ? [plain] : [plain, withPort];
    }
}

