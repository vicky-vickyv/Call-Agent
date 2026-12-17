using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IVRAgent.Infrastructure.External.Twilio;

// The token the web phone needs to place calls with the Twilio Voice JS SDK: an HS256 JWT signed with an
// API key secret that says "this browser (identity X) may place calls through TwiML App Y, and receive none".
// When the browser calls, Twilio asks that TwiML App's Voice URL (<PublicUrl>/twiml/client) what to do.
// Ported from the earlier CallAgent project (Twilio's .NET library has no helper for this).
public static class TwilioAccessToken
{
    public static string Create(
        string accountSid, string apiKeySid, string apiKeySecret,
        string identity, string twimlAppSid, TimeSpan lifetime, DateTimeOffset now)
    {
        var header = new Dictionary<string, object>
        {
            ["typ"] = "JWT",
            ["alg"] = "HS256",
            ["cty"] = "twilio-fpa;v=1",
        };

        var issuedAt = now.ToUnixTimeSeconds();
        var payload = new Dictionary<string, object>
        {
            ["jti"] = $"{apiKeySid}-{issuedAt}",
            ["iss"] = apiKeySid,
            ["sub"] = accountSid,
            ["iat"] = issuedAt,
            ["nbf"] = issuedAt,
            ["exp"] = issuedAt + (long)lifetime.TotalSeconds,
            ["grants"] = new Dictionary<string, object>
            {
                ["identity"] = identity,
                ["voice"] = new Dictionary<string, object>
                {
                    ["outgoing"] = new Dictionary<string, object> { ["application_sid"] = twimlAppSid },
                    ["incoming"] = new Dictionary<string, object> { ["allow"] = false },
                },
            },
        };

        var signingInput = Base64Url(JsonSerializer.SerializeToUtf8Bytes(header)) + "." +
                           Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiKeySecret));
        return signingInput + "." + Base64Url(hmac.ComputeHash(Encoding.ASCII.GetBytes(signingInput)));
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
