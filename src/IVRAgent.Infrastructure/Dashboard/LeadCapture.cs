using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Dashboard;

// One customer per full phone number, and one request per qualifying call. Calling it again for the same call updates that request
// and does not add a second one. A call with no usable number stays its own customer. The follow-up table is copied, not replaced.
public sealed class LeadCapture : ILeadCapture
{
    private readonly IDataAccess _data;
    private readonly AgentOptions _agent;
    private readonly LeadsOptions _options;
    private readonly ILogger _logger;

    public LeadCapture(IDataAccess data, IOptions<AgentOptions> options, ILogger<LeadCapture> logger)
    {
        _data = data;
        _agent = options.Value;
        _options = _agent.Leads;
        _logger = logger;
    }

    public bool Enabled => SqlGuard.IsTableName(LeadTable) && SqlGuard.IsTableName(RequestTable);

    private string LeadTable => _options.LeadTable?.Trim() ?? "";
    private string RequestTable => _options.RequestTable?.Trim() ?? "";
    private string Connection => string.IsNullOrWhiteSpace(_options.Connection) ? "Data" : _options.Connection.Trim();

    private string HistoryConnection
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_agent.PostCall.Connection))
                return _agent.PostCall.Connection.Trim();
            return string.IsNullOrWhiteSpace(_agent.CallHistory.Connection) ? Connection : _agent.CallHistory.Connection.Trim();
        }
    }

    public async Task SyncCallAsync(string? callSid, CancellationToken ct)
    {
        if (!Enabled)
            return;
        try
        {
            await SyncAsync(callSid, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "LEADS [{Sid}] the lead was not updated", callSid);
        }
    }

    public async Task<LeadMigrationResult> MigrateAsync(CancellationToken ct)
    {
        if (!Enabled)
            return new LeadMigrationResult(false, "The lead tables are not set (Agent:Leads:LeadTable, RequestTable).", 0, 0, 0, 0, 0);
        var found = await QualifyingAsync(ct);
        if (!found.Ok)
            return new LeadMigrationResult(false, found.Error, 0, 0, 0, 0, 0);

        var created = 0;
        var updated = 0;
        var skipped = 0;
        var failed = 0;
        foreach (var sid in found.Sids)
        {
            switch (await SyncAsync(sid, ct))
            {
                case Outcome.Created: created++; break;
                case Outcome.Updated: updated++; break;
                case Outcome.Failed: failed++; break;
                default: skipped++; break;
            }
        }
        var error = failed == 0 ? null : failed.ToString(CultureInfo.InvariantCulture) + " call(s) were not copied.";
        return new LeadMigrationResult(failed == 0, error, found.Sids.Count, created, updated, skipped, failed);
    }

    private async Task<Outcome> SyncAsync(string? callSid, CancellationToken ct)
    {
        var sid = callSid?.Trim();
        if (sid is null || !IsCallSid(sid) || !Enabled)
            return Outcome.Skipped;

        var history = _agent.CallHistory.Table?.Trim() ?? "";
        if (!SqlGuard.IsTableName(history))
            return Outcome.Failed;
        var historyResult = await _data.QueryAsync(new DataQuery("lead call", HistoryConnection, $"""
            SELECT TOP (1) h.CallSid, CONVERT(varchar(33), h.StartedAt, 127) AS StartedAt, h.CallerNumber, h.EndFlow, h.RequestSaved
            FROM {SqlGuard.QuoteTable(history)} h
            WHERE h.CallSid = @sid
            """, 1, 10, MaxCellChars: 2000), new Dictionary<string, string?> { ["sid"] = sid }, "leads", ct);
        if (!historyResult.Ok)
            return Outcome.Failed;
        var call = historyResult.Rows.FirstOrDefault();
        if (call is null)
            return Outcome.Skipped;

        var analysisResult = await AnalysisAsync(sid, ct);
        if (!analysisResult.Ok)
            return Outcome.Failed;
        var analysis = analysisResult.Row;
        var requestSaved = Yes(Cell(call, "RequestSaved"));
        var review = analysis is not null && LeadBoard.IsReviewLead(Yes(Cell(analysis, "NeedsHuman")), Cell(analysis, "Outcome"), Cell(analysis, "Intent"), Cell(analysis, "LeadPriority"));
        if (!review && !requestSaved)
            return Outcome.Skipped;

        var whenText = Cell(call, "StartedAt");
        var at = ParseWhen(whenText) ?? DateTimeOffset.UtcNow;
        var rawPhone = Cell(call, "CallerNumber");
        var phoneKey = LeadBoard.PhoneKey(rawPhone);
        var reason = Clip(LeadBoard.ReasonFor(review, review && Yes(Cell(analysis, "NeedsHuman")), Cell(analysis, "NeedsHumanReason"), Cell(analysis, "Summary"), Cell(analysis, "Intent"), Cell(call, "EndFlow")), 2000) ?? "Request";
        var priority = Clip(LeadBoard.BadgeFor(review, Cell(analysis, "LeadPriority")), 10) ?? "medium";
        var name = Clip(Cell(analysis, "CustomerName"), 200);

        var existingLead = await FindRequestLeadAsync(sid, ct);
        if (existingLead is { } leadId)
        {
            var set = new Dictionary<string, object?> { ["Priority"] = priority, ["Reason"] = reason, ["UpdatedAt"] = DateTime.UtcNow };
            var updated = await _data.UpdateAsync(Connection, RequestTable, set, "CallSid", sid, "leads", ct);
            if (!updated.Ok)
                return Outcome.Failed;
            await TouchLeadAsync(leadId, rawPhone, name, at, ct);
            return Outcome.Updated;
        }

        var lead = await FindOrCreateLeadAsync(phoneKey, rawPhone, name, at, ct);
        if (lead is null)
            return Outcome.Failed;
        var follow = await FollowUpAsync(sid, ct);
        var status = follow.Status ?? "new";
        var row = new Dictionary<string, object?>
        {
            ["LeadRequestId"] = Guid.NewGuid(),
            ["LeadId"] = lead.Value,
            ["CallSid"] = sid,
            ["RequestedAt"] = at,
            ["Priority"] = priority,
            ["Reason"] = reason,
            ["Status"] = status,
            ["HandledBy"] = follow.HandledBy,
            ["Note"] = follow.Note,
            ["UpdatedAt"] = DateTime.UtcNow,
        };
        var inserted = await _data.InsertAsync(Connection, RequestTable, row, "leads", ct);
        if (inserted.Ok)
            return Outcome.Created;
        if (!Duplicate(inserted.Error))
            return Outcome.Failed;
        var raced = await _data.UpdateAsync(Connection, RequestTable, new Dictionary<string, object?> { ["Priority"] = priority, ["Reason"] = reason, ["UpdatedAt"] = DateTime.UtcNow }, "CallSid", sid, "leads", ct);
        return raced.Ok ? Outcome.Updated : Outcome.Failed;
    }

    private async Task<Guid?> FindOrCreateLeadAsync(string? phoneKey, string? rawPhone, string? name, DateTimeOffset at, CancellationToken ct)
    {
        if (phoneKey is not null)
        {
            var found = await FindLeadByPhoneAsync(phoneKey, ct);
            if (found is { } existing)
            {
                await TouchLeadAsync(existing, rawPhone, name, at, ct);
                return existing;
            }
        }

        var leadId = Guid.NewGuid();
        var row = new Dictionary<string, object?>
        {
            ["LeadId"] = leadId,
            ["PhoneKey"] = phoneKey,
            ["PhoneDisplay"] = Clip(PhoneMask.Shown(rawPhone), 40),
            ["DisplayName"] = name,
            ["CreatedAt"] = DateTime.UtcNow,
            ["UpdatedAt"] = DateTime.UtcNow,
        };
        var inserted = await _data.InsertAsync(Connection, LeadTable, row, "leads", ct);
        if (inserted.Ok)
            return leadId;
        if (phoneKey is null || !Duplicate(inserted.Error))
            return null;
        var winner = await FindLeadByPhoneAsync(phoneKey, ct);
        if (winner is { } id)
            await TouchLeadAsync(id, rawPhone, name, at, ct);
        return winner;
    }

    private async Task TouchLeadAsync(Guid leadId, string? rawPhone, string? name, DateTimeOffset at, CancellationToken ct)
    {
        var current = await OneAsync(Connection, "lead row", $"""
            SELECT TOP (1) LeadId, PhoneDisplay, DisplayName FROM {SqlGuard.QuoteTable(LeadTable)} WHERE LeadId = @sid
            """, leadId.ToString("D"), ct);
        if (current is null)
            return;
        var newestText = await OneAsync(Connection, "lead newest", $"""
            SELECT TOP (1) CONVERT(varchar(33), RequestedAt, 127) AS RequestedAt FROM {SqlGuard.QuoteTable(RequestTable)} WHERE LeadId = @sid ORDER BY RequestedAt DESC
            """, leadId.ToString("D"), ct);
        var newest = ParseWhen(Cell(newestText, "RequestedAt"));
        var changes = new Dictionary<string, object?>();
        var shown = PhoneMask.Shown(rawPhone);
        var display = Cell(current, "PhoneDisplay");
        var incomingPlus = rawPhone?.TrimStart().StartsWith('+') == true;
        var storedPlus = display?.Contains('+', StringComparison.Ordinal) == true;
        if (shown is not null && (display is null || (incomingPlus && !storedPlus)))
            changes["PhoneDisplay"] = Clip(shown, 40);
        var currentName = Cell(current, "DisplayName");
        if (!string.IsNullOrWhiteSpace(name) && (string.IsNullOrWhiteSpace(currentName) || newest is null || at >= newest))
            changes["DisplayName"] = name;
        if (changes.Count == 0)
            return;
        changes["UpdatedAt"] = DateTime.UtcNow;
        await _data.UpdateAsync(Connection, LeadTable, changes, "LeadId", leadId, "leads", ct);
    }

    private async Task<Guid?> FindRequestLeadAsync(string callSid, CancellationToken ct)
    {
        var row = await OneAsync(Connection, "lead request", $"SELECT TOP (1) LeadId FROM {SqlGuard.QuoteTable(RequestTable)} WHERE CallSid = @sid", callSid, ct);
        return Guid.TryParse(Cell(row, "LeadId"), out var id) ? id : null;
    }

    private async Task<Guid?> FindLeadByPhoneAsync(string phoneKey, CancellationToken ct)
    {
        var row = await OneAsync(Connection, "lead by phone", $"SELECT TOP (1) LeadId FROM {SqlGuard.QuoteTable(LeadTable)} WHERE PhoneKey = @sid", phoneKey, ct);
        return Guid.TryParse(Cell(row, "LeadId"), out var id) ? id : null;
    }

    private async Task<(string? Status, string? HandledBy, string? Note)> FollowUpAsync(string callSid, CancellationToken ct)
    {
        var table = _options.Table?.Trim() ?? "";
        if (!SqlGuard.IsTableName(table))
            return ("new", null, null);
        var row = await OneAsync(Connection, "lead follow up", $"SELECT TOP (1) Status, HandledBy, Note FROM {SqlGuard.QuoteTable(table)} WHERE CallSid = @sid", callSid, ct);
        var status = Cell(row, "Status")?.ToLowerInvariant();
        if (status is not ("new" or "contacted" or "done"))
            status = "new";
        return (status, Clip(Cell(row, "HandledBy"), 200), Clip(Cell(row, "Note"), 500));
    }

    private async Task<(bool Ok, IReadOnlyDictionary<string, string?>? Row)> AnalysisAsync(string callSid, CancellationToken ct)
    {
        var analysis = _agent.PostCall.Analysis.Table?.Trim() ?? "";
        if (!SqlGuard.IsTableName(analysis))
            return (true, null);
        var result = await _data.QueryAsync(new DataQuery("lead analysis", HistoryConnection, $"""
            SELECT TOP (1) a.Intent, a.Outcome, a.LeadPriority, a.NeedsHuman, a.NeedsHumanReason, a.Summary, JSON_VALUE(a.Analytics, '$.review.customer.name') AS CustomerName
            FROM {SqlGuard.QuoteTable(analysis)} a
            WHERE a.CallSid = @sid
            """, 1, 10, MaxCellChars: 2000), new Dictionary<string, string?> { ["sid"] = callSid }, "leads", ct);
        return result.Ok ? (true, result.Rows.FirstOrDefault()) : (false, null);
    }

    private async Task<(bool Ok, string? Error, List<string> Sids)> QualifyingAsync(CancellationToken ct)
    {
        var view = _agent.PostCall.Analysis.View?.Trim() ?? "";
        var analysis = _agent.PostCall.Analysis.Table?.Trim() ?? "";
        var history = _agent.CallHistory.Table?.Trim() ?? "";
        if (!SqlGuard.IsTableName(view) || !SqlGuard.IsTableName(analysis) || !SqlGuard.IsTableName(history))
            return (false, "The call history or the reviews are not set up.", []);

        var qualify = "v.NeedsHuman = 1 OR LOWER(ISNULL(v.Outcome, '')) LIKE '%callback%' OR LOWER(ISNULL(v.Intent, '')) LIKE '%callback%' OR LOWER(ISNULL(v.LeadPriority, '')) = 'high' OR v.RequestSaved = 1";
        var reviews = await _data.QueryAsync(new DataQuery("lead migrate reviews", HistoryConnection, $"""
            SELECT TOP (8000) v.CallSid
            FROM {SqlGuard.QuoteTable(view)} v
            INNER JOIN {SqlGuard.QuoteTable(analysis)} a ON a.CallSid = v.CallSid
            WHERE {qualify}
            ORDER BY v.StartedAt DESC
            """, 8000, 30), new Dictionary<string, string?>(), "leads", ct);
        if (!reviews.Ok)
            return (false, "Qualifying reviews could not be read.", []);
        if (reviews.Truncated)
            return (false, "There are more qualifying reviews than the copy can take.", []);

        var saved = await _data.QueryAsync(new DataQuery("lead migrate requests", HistoryConnection, $"""
            SELECT TOP (8000) h.CallSid
            FROM {SqlGuard.QuoteTable(history)} h
            WHERE h.RequestSaved = 1 AND NOT EXISTS (SELECT 1 FROM {SqlGuard.QuoteTable(analysis)} a WHERE a.CallSid = h.CallSid)
            ORDER BY h.StartedAt DESC
            """, 8000, 30), new Dictionary<string, string?>(), "leads", ct);
        if (!saved.Ok)
            return (false, "Saved requests could not be read.", []);
        if (saved.Truncated)
            return (false, "There are more saved requests than the copy can take.", []);

        var sids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in reviews.Rows.Concat(saved.Rows))
        {
            var sid = Cell(row, "CallSid");
            if (sid is not null && seen.Add(sid))
                sids.Add(sid);
        }
        return (true, null, sids);
    }

    private async Task<IReadOnlyDictionary<string, string?>?> OneAsync(string connection, string name, string sql, string sid, CancellationToken ct)
    {
        var result = await _data.QueryAsync(new DataQuery(name, connection, sql, 1, 10, MaxCellChars: 2000), new Dictionary<string, string?> { ["sid"] = sid }, "leads", ct);
        return result.Ok ? result.Rows.FirstOrDefault() : null;
    }

    private static bool Duplicate(string? error) =>
        error is not null && (error.Contains("duplicate", StringComparison.OrdinalIgnoreCase) || error.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase));

    private static bool IsCallSid(string sid) => sid.Length is >= 8 and <= 64 && sid.All(char.IsAsciiLetterOrDigit);

    private static bool Yes(string? value) => value is "yes" or "1" or "true";

    private static DateTimeOffset? ParseWhen(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    private static string? Cell(IReadOnlyDictionary<string, string?>? row, string key) =>
        row is not null && row.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string? Clip(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private enum Outcome { Skipped, Created, Updated, Failed }
}
