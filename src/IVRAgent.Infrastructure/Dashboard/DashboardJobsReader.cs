using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Dashboard;

// The post-call jobs as they really are (Agent:PostCall:Table, dbo.PostCallJob), for the dashboard's Post-call processing page: one row per call and stage made in the period.
// A call with no job at a stage was never queued for it (calls from before the post-call work, or a stage that does not apply): the page says so instead of "pending".
public sealed class DashboardJobsReader : IDashboardJobsReader
{
    private readonly IDataAccess _data;
    private readonly PostCallOptions _options;
    private readonly CallHistoryOptions _history;

    public DashboardJobsReader(IDataAccess data, IOptions<AgentOptions> options)
    {
        _data = data;
        _options = options.Value.PostCall;
        _history = options.Value.CallHistory;
    }

    public bool Enabled => SqlGuard.IsTableName(_options.Table?.Trim() ?? "");

    public async Task<DashboardJobsResult> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (!Enabled)
            return new DashboardJobsResult(false, "The post-call jobs table is not set (Agent:PostCall:Table).", []);

        var table = SqlGuard.QuoteTable(_options.Table.Trim());
        var connection = !string.IsNullOrWhiteSpace(_options.Connection) ? _options.Connection.Trim() : string.IsNullOrWhiteSpace(_history.Connection) ? "Data" : _history.Connection.Trim();
        var args = new Dictionary<string, string?>
        {
            ["from"] = from.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            ["to"] = to.UtcDateTime.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),   // a job is made when its call ends, a little after the call started
        };
        var rows = await _data.QueryAsync(new DataQuery("dashboard post-call jobs", connection,
            $"SELECT TOP (2000) CallSid, Stage, Status, Attempts, LEFT(LastError, 200) AS LastError FROM {table} WHERE CreatedAt >= @from AND CreatedAt <= @to ORDER BY CreatedAt DESC",
            2000, 5), args, "dashboard", ct);
        if (!rows.Ok)
            return new DashboardJobsResult(false, "The post-call jobs could not be read.", []);

        string? Get(IReadOnlyDictionary<string, string?> row, string key) => row.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        return new DashboardJobsResult(true, null, rows.Rows.Select(r => new DashboardJobDto(Get(r, "CallSid"), Get(r, "Stage"), Get(r, "Status"),
            int.TryParse(Get(r, "Attempts"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0, Get(r, "LastError"))).ToList());
    }
}
