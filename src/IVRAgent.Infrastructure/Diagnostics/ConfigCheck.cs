using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Infrastructure.Diagnostics;

public enum ConfigKind { Text, Connection, Phone }

public sealed record ConfigSpec(string Key, string UsedFor, bool Required, bool Secret = false, Func<string, bool>? LooksRight = null, ConfigKind Kind = ConfigKind.Text);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConfigState { Set, Missing, LooksWrong, NotSet }

// One setting as the check sees it: where its value comes from, and the value only when it is not a secret (a phone number masked, a connection described
// without its credentials).
public sealed record ConfigStatus(string Key, string UsedFor, bool Required, ConfigState State, string Source, string? Shown);

// The settings this PC must have and the ones it may have: whether each is set, and in WHICH file or variable it was found. Run once at start-up (one CONFIG line
// per setting) and by GET /api/setup/config. Secrets are only ever "set" or "missing".
public sealed class ConfigCheck
{
    public static readonly IReadOnlyList<ConfigSpec> Specs =
    [
        .. SecretsCheck.Required.Select(s => new ConfigSpec(s.Key, s.UsedFor, Required: true, Secret: true, s.LooksRight)),
        new("PublicUrl", "the tunnel Twilio calls: <PublicUrl>/twiml/voice", Required: true, LooksRight: v => v.StartsWith("https://", StringComparison.OrdinalIgnoreCase)),
        new("ConnectionStrings:Data", "the database the flows read and the call history is saved in", Required: true, Kind: ConfigKind.Connection),
        new("Twilio:PhoneNumber", "our number: the dev phone dials it and the Twilio check looks for it", Required: false, Kind: ConfigKind.Phone),
        new("Twilio:ApiKeySid", "the dev phone (signs the browser's token)", Required: false, Secret: true),
        new("Twilio:ApiKeySecret", "the dev phone (signs the browser's token)", Required: false, Secret: true),
        new("Twilio:TwimlAppSid", "the dev phone (the TwiML App of the browser's call)", Required: false, Secret: true),
        new("Agent:Leads:Table", "the table of the dashboard's follow-up board (not set: no board)", Required: false),
        new("Agent:CallHistory:Table", "the table of finished calls (not set: no call history is saved)", Required: false),
        new("Agent:CallHistory:TurnTable", "the table of the replies of each call (not set: those rows are not saved)", Required: false),
        new("Agent:CallHistory:StepTable", "the table of the steps of each call (not set: those rows are not saved)", Required: false),
        new("Agent:Calendar:CalendarId", "the calendar the meetings are put on (not set: no calendar)", Required: false),
        new("Agent:Calendar:KeyFile", "the service account's key file for that calendar (a path: its content is never shown)", Required: false, Secret: true),
        new("Agent:Calendar:Table", "the table of meetings the calendar sync reads (not set: no calendar sync)", Required: false),
        new("Agent:Calendar:EventTable", "the table of what happened to each meeting (not set: no calendar sync)", Required: false),
        new("Agent:Recording:WholeCall", "Twilio also records the whole call, also the part passed to a person (true or false; needs PublicUrl, and Agent:Recording:Enabled on)",
            Required: false, LooksRight: v => bool.TryParse(v, out _)),
    ];

    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<ConfigCheck> _logger;

    public ConfigCheck(IConfiguration config, IWebHostEnvironment env, ILogger<ConfigCheck> logger)
    {
        _config = config;
        _env = env;
        _logger = logger;
    }

    public IReadOnlyList<ConfigStatus> Check() => Check(_config);

    public static IReadOnlyList<ConfigStatus> Check(IConfiguration config) => SpecsFor(config).Select(spec => StatusOf(spec, config)).ToList();

    // The fixed settings, and one more for every other connection the settings name (a flow reads it by that name): the code knows no client database
    public static IReadOnlyList<ConfigSpec> SpecsFor(IConfiguration config) =>
    [
        .. Specs,
        .. config.GetSection("ConnectionStrings").GetChildren()
            .Where(c => !Specs.Any(s => string.Equals(s.Key, "ConnectionStrings:" + c.Key, StringComparison.OrdinalIgnoreCase)))
            .Select(c => new ConfigSpec("ConnectionStrings:" + c.Key, $"a database the flows read by the name \"{c.Key}\", only READ, never written (not set: the flows that use it cannot answer)",
                Required: false, Kind: ConfigKind.Connection)),
    ];

    public static ConfigStatus StatusOf(ConfigSpec spec, IConfiguration config)
    {
        var value = config[spec.Key]?.Trim();
        if (string.IsNullOrEmpty(value))
            return new ConfigStatus(spec.Key, spec.UsedFor, spec.Required, spec.Required ? ConfigState.Missing : ConfigState.NotSet, "not set", null);
        var state = spec.LooksRight is null || spec.LooksRight(value) ? ConfigState.Set : ConfigState.LooksWrong;
        return new ConfigStatus(spec.Key, spec.UsedFor, spec.Required, state, SourceOf(config, spec.Key), spec.Secret ? null : Shown(spec.Kind, value));
    }

    // The last source that holds a value for the key wins, so the first one found from the end is the one in use
    public static string SourceOf(IConfiguration config, string key)
    {
        if (config is not IConfigurationRoot root)
            return "unknown";
        foreach (var provider in root.Providers.Reverse())
            if (provider.TryGet(key, out var value) && !string.IsNullOrEmpty(value))
                return Describe(provider);
        return "not set";
    }

    private static string Describe(IConfigurationProvider provider) => provider switch
    {
        JsonConfigurationProvider json => string.Equals(json.Source.Path, "secrets.json", StringComparison.OrdinalIgnoreCase) ? "user secrets" : Path.GetFileName(json.Source.Path) ?? "a json file",
        EnvironmentVariablesConfigurationProvider => "environment variable",
        CommandLineConfigurationProvider => "command line",
        MemoryConfigurationProvider => "in-memory settings",
        _ => provider.GetType().Name.Replace("ConfigurationProvider", ""),
    };

    private static string? Shown(ConfigKind kind, string value) => kind switch
    {
        ConfigKind.Phone => PhoneMask.Mask(value),
        ConfigKind.Connection => DescribeConnection(value),
        _ => value.Length <= 120 ? value : value[..120] + "...",
    };

    // "database Call Agent on .\SQLEXPRESS": never the rest of a connection string
    private static string DescribeConnection(string connection)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connection);
            return $"database {builder.InitialCatalog} on {builder.DataSource}";
        }
        catch (ArgumentException)
        {
            return "a connection string";
        }
    }

    // Called once at start-up: one CONFIG line per setting, so a missing one is the first thing seen
    public IReadOnlyList<ConfigStatus> LogReport()
    {
        var settingsFile = $"appsettings.{_env.EnvironmentName}.json";
        var report = Check();
        foreach (var s in report)
        {
            switch (s.State)
            {
                case ConfigState.Set:
                    _logger.LogInformation("CONFIG {Key} is set ({UsedFor}), from {Source}{Shown}", s.Key, s.UsedFor, s.Source, s.Shown is null ? "" : $": {s.Shown}");
                    break;
                case ConfigState.Missing:
                    _logger.LogWarning("CONFIG {Key} is missing ({UsedFor}): add it to {File} or an environment variable", s.Key, s.UsedFor, settingsFile);
                    break;
                case ConfigState.LooksWrong:
                    _logger.LogWarning("CONFIG {Key} looks wrong ({UsedFor}), from {Source}: check it was put in the right entry", s.Key, s.UsedFor, s.Source);
                    break;
                default:
                    _logger.LogInformation("CONFIG {Key} is not set ({UsedFor})", s.Key, s.UsedFor);
                    break;
            }
        }

        var required = report.Where(s => s.Required).ToList();
        var ready = required.Count(s => s.State == ConfigState.Set);
        _logger.LogInformation("CONFIG {Ready} of {Total} required settings ready{Rest}", ready, required.Count, ready == required.Count ? "" : $", {required.Count - ready} to fix");
        return report;
    }
}
