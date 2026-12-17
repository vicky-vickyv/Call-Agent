using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Dashboard;

// The column a person chose for a call (Agent:Leads: Connection, Table). CallSid is the key. Status is new, contacted, or done.
// This only reads and updates the table, with the common executor; its name is a setting (Sql/17-lead-followup.sql creates it).
public sealed class DashboardLeadsStore : IDashboardLeadsStore
{
    private const string NotSet = "The leads table is not set (Agent:Leads:Table).";

    private readonly IDataAccess _data;
    private readonly LeadsOptions _options;

    public DashboardLeadsStore(IDataAccess data, IOptions<AgentOptions> options)
    {
        _data = data;
        _options = options.Value.Leads;
    }

    public bool Enabled => SqlGuard.IsTableName(_options.Table?.Trim() ?? "");

    private string Connection => string.IsNullOrWhiteSpace(_options.Connection) ? "Data" : _options.Connection.Trim();

    public async Task<LeadReadResult> ReadAsync(CancellationToken ct)
    {
        if (!Enabled)
            return new LeadReadResult(false, NotSet, []);

        var rows = await _data.QueryAsync(new DataQuery("dashboard leads", Connection, $"""
            SELECT TOP (2000) CallSid, Status, HandledBy, Note, CONVERT(varchar(19), UpdatedAt, 126) + 'Z' AS UpdatedAt
            FROM {SqlGuard.QuoteTable(_options.Table.Trim())}
            ORDER BY UpdatedAt DESC
            """, 2000, 8, MaxCellChars: 500), new Dictionary<string, string?>(), "dashboard", ct);
        if (!rows.Ok)
            return new LeadReadResult(false, "Lead status could not be read.", []);

        string? Get(IReadOnlyDictionary<string, string?> row, string key) => row.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        var list = new List<LeadDto>();
        foreach (var row in rows.Rows)
        {
            var sid = Get(row, "CallSid");
            var status = Normalize(Get(row, "Status"));
            if (sid is null || status is null)
                continue;
            list.Add(new LeadDto(sid, status, Get(row, "HandledBy"), Get(row, "Note"), Get(row, "UpdatedAt")));
        }
        return new LeadReadResult(true, null, list);
    }

    public async Task<LeadSaveResult> SaveAsync(string? callSid, string? status, string handledBy, CancellationToken ct)
    {
        var sid = callSid?.Trim();
        var column = Normalize(status);
        if (sid is null || !IsCallSid(sid) || column is null)
            return new LeadSaveResult(null, null, true);
        if (!Enabled)
            return new LeadSaveResult(null, NotSet, false);
        var table = _options.Table.Trim();

        var who = Clip(handledBy, 200) ?? "Operator";
        var when = DateTime.UtcNow;
        var set = new Dictionary<string, object?> { ["Status"] = column, ["HandledBy"] = who, ["UpdatedAt"] = when };
        var updated = await _data.UpdateAsync(Connection, table, set, "CallSid", sid, "dashboard", ct);
        if (!updated.Ok)
            return new LeadSaveResult(null, "The lead could not be saved.", false);
        if (updated.Rows == 0)
        {
            var insert = new Dictionary<string, object?>(set) { ["CallSid"] = sid };
            var inserted = await _data.InsertAsync(Connection, table, insert, "dashboard", ct);
            if (!inserted.Ok)
            {
                updated = await _data.UpdateAsync(Connection, table, set, "CallSid", sid, "dashboard", ct);
                if (!updated.Ok || updated.Rows == 0)
                    return new LeadSaveResult(null, "The lead could not be saved.", false);
            }
        }
        var stamp = when.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + "Z";
        return new LeadSaveResult(new LeadDto(sid, column, who, null, stamp), null, false);
    }

    private static string? Normalize(string? status)
    {
        var text = status?.Trim().ToLowerInvariant();
        return text is "new" or "contacted" or "done" ? text : null;
    }

    private static bool IsCallSid(string sid) => sid.Length is >= 8 and <= 64 && sid.All(char.IsAsciiLetterOrDigit);

    private static string? Clip(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
