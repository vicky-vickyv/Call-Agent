using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Dashboard;

// The meetings the calls booked (Agent:Calendar: Connection, Table: dbo.Meeting), for the dashboard's meetings page: the ones made in the
// period or set to happen in it. Read only, with the common executor; the table's name is a setting. Phone numbers are masked as everywhere else on the dashboard,
// and no e-mail address leaves the database.
public sealed class DashboardMeetingsReader : IDashboardMeetingsReader
{
    private readonly IDataAccess _data;
    private readonly CalendarOptions _options;

    public DashboardMeetingsReader(IDataAccess data, IOptions<AgentOptions> options)
    {
        _data = data;
        _options = options.Value.Calendar;
    }

    public bool Enabled => SqlGuard.IsTableName(_options.Table?.Trim() ?? "");

    public async Task<DashboardMeetingsResult> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (!Enabled)
            return new DashboardMeetingsResult(false, "The meetings table is not set (Agent:Calendar:Table).", []);

        var table = SqlGuard.QuoteTable(_options.Table.Trim());
        // the times are kept in UTC (datetime2): they are compared and returned as ISO text with a Z, so the page shows them in the viewer's own time
        var args = new Dictionary<string, string?>
        {
            ["from"] = from.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            ["to"] = to.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        };
        var sql = $"""
            SELECT TOP (500) MeetingRef, Kind, Status, SyncStatus, SyncError, Title, CustomerName, CompanyName, Phone, PreferredText,
                   CONVERT(varchar(19), StartsAtUtc, 126) + 'Z' AS StartsAt, CONVERT(varchar(19), EndsAtUtc, 126) + 'Z' AS EndsAt, TimeZone,
                   CONVERT(varchar(19), CreatedAt, 126) + 'Z' AS CreatedAt, CallSid, CalendarEventUrl
            FROM {table}
            WHERE (CreatedAt >= @from AND CreatedAt <= @to) OR (StartsAtUtc >= @from AND StartsAtUtc <= @to)
            ORDER BY COALESCE(StartsAtUtc, CreatedAt) DESC
            """;
        var rows = await _data.QueryAsync(new DataQuery("dashboard meetings", string.IsNullOrWhiteSpace(_options.Connection) ? "Data" : _options.Connection.Trim(), sql, 500, 5),
            args, "dashboard", ct);
        if (!rows.Ok)
            return new DashboardMeetingsResult(false, "The meetings could not be read.", []);

        string? Get(IReadOnlyDictionary<string, string?> row, string key) => row.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        return new DashboardMeetingsResult(true, null, rows.Rows.Select(r => new DashboardMeetingDto(Get(r, "MeetingRef"), Get(r, "Kind"), Get(r, "Status"), Get(r, "SyncStatus"), Get(r, "SyncError"),
            Get(r, "Title"), Get(r, "CustomerName"), Get(r, "CompanyName"), PhoneMask.Shown(Get(r, "Phone")), Get(r, "PreferredText"),
            Get(r, "StartsAt"), Get(r, "EndsAt"), Get(r, "TimeZone"), Get(r, "CreatedAt"), Get(r, "CallSid"), Get(r, "CalendarEventUrl"))).ToList());
    }
}
