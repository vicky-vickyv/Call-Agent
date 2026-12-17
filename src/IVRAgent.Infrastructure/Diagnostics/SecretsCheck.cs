using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration.UserSecrets;

namespace IVRAgent.Infrastructure.Diagnostics;

// The API keys this app needs, and whether each one is present. Values are never logged or returned:
// only "set", "missing" or "looks wrong" (a cheap shape check that catches a key pasted into the wrong box).
//
// Where they come from: appsettings.Development.json (local), Staging/Production on the host, or environment variables
// with "__" for ":" (OpenAI__ApiKey), or Visual Studio's user-secrets. ConfigCheck says which one each value was found in.
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SecretState { Set, Missing, LooksWrong }

public sealed record SecretSpec(string Key, string UsedFor, Func<string, bool>? LooksRight = null);

public sealed record SecretStatus(string Key, string UsedFor, SecretState State);

public sealed class SecretsCheck
{
    public static readonly IReadOnlyList<SecretSpec> Required =
    [
        new("OpenAI:ApiKey",     "LLM replies",         v => v.StartsWith("sk-", StringComparison.Ordinal)),
        new("Deepgram:ApiKey",   "speech to text and text to speech"),
        new("Twilio:AccountSid", "phone calls",         v => v.Length == 34 && v.StartsWith("AC", StringComparison.Ordinal)),
        new("Twilio:AuthToken",  "phone calls and webhook signatures", v => v.Length == 32),
    ];

    private readonly IConfiguration _config;

    public SecretsCheck(IConfiguration config) => _config = config;

    public IReadOnlyList<SecretStatus> Check() => Check(_config);

    public static IReadOnlyList<SecretStatus> Check(IConfiguration config) =>
        Required.Select(spec => new SecretStatus(spec.Key, spec.UsedFor, StateOf(spec, config[spec.Key]))).ToList();

    public static SecretState StateOf(SecretSpec spec, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return SecretState.Missing;
        return spec.LooksRight is null || spec.LooksRight(value.Trim()) ? SecretState.Set : SecretState.LooksWrong;
    }

    // Which user-secrets file this build reads (from <UserSecretsId> in the .csproj). Keys saved in Visual Studio
    // under a different id are invisible to the app.
    public static (string? Id, string? File, bool Exists) UserSecretsFile(Assembly assembly)
    {
        var id = assembly.GetCustomAttribute<UserSecretsIdAttribute>()?.UserSecretsId;
        if (string.IsNullOrWhiteSpace(id))
            return (null, null, false);
        var file = PathHelper.GetSecretsPathFromSecretsId(id);
        return (id, file, System.IO.File.Exists(file));
    }
}
