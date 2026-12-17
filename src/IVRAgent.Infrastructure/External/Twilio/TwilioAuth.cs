using System.Net.Http.Headers;
using System.Text;
using IVRAgent.Application.Options;

namespace IVRAgent.Infrastructure.External.Twilio;

// How the agent signs in to Twilio's REST API: the account with its token, or else the web phone's API key
internal static class TwilioAuth
{
    public static (string Account, string User, string Secret)? Credentials(TwilioOptions options)
    {
        var account = options.AccountSid?.Trim();
        if (string.IsNullOrEmpty(account))
            return null;
        if (options.AuthToken?.Trim() is { Length: > 0 } token)
            return (account, account, token);
        if (options.ApiKeySid?.Trim() is { Length: > 0 } key && options.ApiKeySecret?.Trim() is { Length: > 0 } keySecret)
            return (account, key, keySecret);
        return null;
    }

    public static AuthenticationHeaderValue Header((string Account, string User, string Secret) c) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.User}:{c.Secret}")));
}
