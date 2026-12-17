using System.Text;
using Karambolo.Extensions.Logging.File;

namespace IVRAgent.Api.Infrastructure;

// One log entry = one line, so the daily log file (logs/log-<date>.txt) can be searched and read top to bottom:
//
//   2026-10-27 11:47:39.255 INF SecretsCheck         SECRETS OpenAI:ApiKey is set
//
// (The default format spends two lines per entry: a header, then the message.)
// An exception is written on the lines right under its entry.
public sealed class OneLineLogTextBuilder : FileLogEntryTextBuilder
{
    public static new readonly OneLineLogTextBuilder Instance = new();

    public override void BuildEntryText(
        StringBuilder sb, string categoryName, LogLevel logLevel, EventId eventId, string? message,
        Exception? exception, IExternalScopeProvider? scopeProvider, DateTimeOffset timestamp)
    {
        sb.Append(timestamp.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff"))
          .Append(' ').Append(Level(logLevel))
          .Append(' ').Append(ShortCategory(categoryName).PadRight(20))
          .Append(' ').Append((message ?? "").ReplaceLineEndings(" ⏎ "));

        if (exception is not null)
            sb.AppendLine().Append(exception);

        sb.AppendLine();
    }

    public static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace       => "TRC",
        LogLevel.Debug       => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning     => "WRN",
        LogLevel.Error       => "ERR",
        LogLevel.Critical    => "CRT",
        _                    => "???"
    };

    // "IVRAgent.Business.Diagnostics.SecretsCheck" -> "SecretsCheck"
    public static string ShortCategory(string category)
    {
        var dot = category.LastIndexOf('.');
        return dot < 0 ? category : category[(dot + 1)..];
    }
}
