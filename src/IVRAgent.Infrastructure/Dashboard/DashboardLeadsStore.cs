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
    private readonly AgentOptions _agent;
    private readonly LeadsOptions _options;

    public DashboardLeadsStore(IDataAccess data, IOptions<AgentOptions> options)
    {
        _data = data;
        _agent = options.Value;
        _options = _agent.Leads;
    }

    public bool Enabled => SqlGuard.IsTableName(_options.Table?.Trim() ?? "");

    private bool StoredEnabled => SqlGuard.IsTableName(_options.LeadTable?.Trim() ?? "") && SqlGuard.IsTableName(_options.RequestTable?.Trim() ?? "");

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

    // The new tables when they already hold requests; otherwise the grouping of the call rows. An empty request table keeps the old board.
    public async Task<LeadBoardResult> ReadBoardAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (StoredEnabled)
        {
            var stored = await ReadStoredBoardAsync(from, to, ct);
            if (stored is not null)
                return stored;
        }
        return await ReadLegacyBoardAsync(from, to, ct);
    }

    // Qualifying calls in the range, grouped by the full phone number. Older qualifying calls for those numbers are included.
    // The number used to group is never returned; the card carries the masked number only.
    public async Task<LeadBoardResult> ReadLegacyBoardAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (from > to)
            (from, to) = (to, from);
        var view = _agent.PostCall.Analysis.View?.Trim() ?? "";
        var analysis = _agent.PostCall.Analysis.Table?.Trim() ?? "";
        if (!SqlGuard.IsTableName(view) || !SqlGuard.IsTableName(analysis))
            return new LeadBoardResult(false, "The reviews are not set up (Agent:PostCall:Analysis).", []);

        var range = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["from"] = from.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = to.ToString("O", CultureInfo.InvariantCulture),
        };
        var reviews = await SelectAsync("lead board reviews", ReviewSql(view, analysis, "v.StartedAt >= @from AND v.StartedAt <= @to"), range, 8000, ct);
        if (!reviews.Ok)
            return new LeadBoardResult(false, "Leads could not be grouped.", []);
        var saved = await SelectRequestsAsync("h.StartedAt >= @from AND h.StartedAt <= @to", range, 8000, ct);
        if (!saved.Ok)
            return new LeadBoardResult(false, "Leads could not be grouped.", []);

        var bySid = new Dictionary<string, LeadBoardCall>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in reviews.Rows)
            Add(bySid, ToReview(row));
        foreach (var row in saved.Rows)
            Add(bySid, ToRequest(row));
        if (bySid.Count == 0)
            return new LeadBoardResult(true, null, []);

        var forms = PhoneForms(bySid.Values.Select(call => call.Phone));
        for (var i = 0; i < forms.Count; i += 80)
        {
            var slice = forms.Skip(i).Take(80).ToList();
            var (clause, values) = InList("v.CallerNumber", slice, "p");
            var olderReviews = await SelectAsync("lead board history", ReviewSql(view, analysis, clause), values, 8000, ct);
            if (!olderReviews.Ok)
                return new LeadBoardResult(false, "Leads could not be grouped.", []);
            foreach (var row in olderReviews.Rows)
                Add(bySid, ToReview(row));

            var (requestClause, requestValues) = InList("h.CallerNumber", slice, "p");
            var olderSaved = await SelectRequestsAsync(requestClause, requestValues, 8000, ct);
            if (!olderSaved.Ok)
                return new LeadBoardResult(false, "Leads could not be grouped.", []);
            foreach (var row in olderSaved.Rows)
                Add(bySid, ToRequest(row));
        }

        var statuses = await StatusesAsync(bySid.Keys, ct);
        if (statuses is null)
            return new LeadBoardResult(false, "Leads could not be grouped.", []);
        return new LeadBoardResult(true, null, LeadBoard.Group(bySid.Values, statuses, from, to));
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
        await CopyRequestStatusAsync(sid, column, who, when, ct);
        var stamp = when.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + "Z";
        return new LeadSaveResult(new LeadDto(sid, column, who, null, stamp), null, false);
    }

    // The same drag also updates the request row, once that table exists. A failure here leaves the follow-up row, which is what the drag already saved.
    private async Task CopyRequestStatusAsync(string callSid, string status, string handledBy, DateTime when, CancellationToken ct)
    {
        if (!StoredEnabled)
            return;
        var set = new Dictionary<string, object?> { ["Status"] = status, ["HandledBy"] = handledBy, ["UpdatedAt"] = when };
        await _data.UpdateAsync(Connection, _options.RequestTable.Trim(), set, "CallSid", callSid, "dashboard", ct);
    }

    // Null when the request table is missing or still empty, so the caller keeps the grouped board.
    public async Task<LeadBoardResult?> ReadStoredBoardAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (from > to)
            (from, to) = (to, from);
        var lead = SqlGuard.QuoteTable(_options.LeadTable.Trim());
        var request = SqlGuard.QuoteTable(_options.RequestTable.Trim());
        var probe = await _data.QueryAsync(new DataQuery("lead request probe", Connection, $"SELECT TOP (1) CallSid FROM {request}", 1, 8), new Dictionary<string, string?>(), "dashboard", ct);
        if (!probe.Ok || probe.Rows.Count == 0)
            return null;

        var followTable = _options.Table?.Trim() ?? "";
        var follow = SqlGuard.IsTableName(followTable)
            ? $"LEFT JOIN {SqlGuard.QuoteTable(followTable)} f ON f.CallSid = r.CallSid"
            : "";
        var status = string.IsNullOrEmpty(follow)
            ? "r.Status"
            : "CASE WHEN f.Status IN ('new', 'contacted', 'done') THEN f.Status ELSE r.Status END";
        var sql = $"""
            SELECT l.LeadId, l.PhoneKey, l.PhoneDisplay, l.DisplayName, r.CallSid, CONVERT(varchar(33), r.RequestedAt, 127) AS RequestedAt, r.Priority, r.Reason, {status} AS Status
            FROM {request} r
            INNER JOIN {lead} l ON l.LeadId = r.LeadId
            {follow}
            WHERE r.LeadId IN (SELECT r2.LeadId FROM {request} r2 WHERE r2.RequestedAt >= @from AND r2.RequestedAt <= @to)
            ORDER BY r.RequestedAt DESC
            """;
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["from"] = from.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = to.ToString("O", CultureInfo.InvariantCulture),
        };
        var rows = await _data.QueryAsync(new DataQuery("lead board stored", Connection, sql, 8000, 20, MaxCellChars: 2000), values, "dashboard", ct);
        if (!rows.Ok)
            return null;
        return new LeadBoardResult(true, null, CustomersFrom(rows.Rows));
    }

    private static List<LeadCustomerDto> CustomersFrom(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows)
    {
        var groups = new Dictionary<string, List<IReadOnlyDictionary<string, string?>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var leadId = Cell(row, "LeadId");
            var sid = Cell(row, "CallSid");
            if (leadId is null || sid is null)
                continue;
            if (!groups.TryGetValue(leadId, out var list))
                groups[leadId] = list = [];
            if (list.All(existing => !string.Equals(Cell(existing, "CallSid"), sid, StringComparison.OrdinalIgnoreCase)))
                list.Add(row);
        }

        var built = new List<(DateTimeOffset? At, LeadCustomerDto Card)>();
        foreach (var list in groups.Values)
        {
            list.Sort((a, b) =>
            {
                var byTime = Nullable.Compare(ParseWhen(Cell(b, "RequestedAt")), ParseWhen(Cell(a, "RequestedAt")));
                return byTime != 0 ? byTime : string.Compare(Cell(b, "CallSid"), Cell(a, "CallSid"), StringComparison.Ordinal);
            });
            var top = list[0];
            var requests = list.Select(row => new LeadRequestDto(
                Cell(row, "CallSid")!,
                Cell(row, "Reason") ?? "Request",
                Cell(row, "RequestedAt"),
                Cell(row, "Priority") ?? "medium",
                Normalize(Cell(row, "Status")) ?? "new")).ToList();
            var cardStatus = requests.Any(r => r.Status == "new") ? "new" : requests.Any(r => r.Status == "contacted") ? "contacted" : "done";
            var phone = Cell(top, "PhoneDisplay") ?? "";
            var name = Cell(top, "DisplayName");
            if (string.IsNullOrWhiteSpace(name))
                name = string.IsNullOrWhiteSpace(phone) ? "Unknown caller" : phone;
            var id = LeadBoard.CustomerId(Cell(top, "PhoneKey"), requests[0].CallSid);
            var first = requests[0];
            built.Add((ParseWhen(Cell(top, "RequestedAt")), new LeadCustomerDto(id, name, phone, cardStatus, first.CallSid, first.Priority, first.Reason, first.When, requests)));
        }
        built.Sort((a, b) => Nullable.Compare(b.At, a.At));
        return built.Select(x => x.Card).ToList();
    }

    private string ReviewConnection
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_agent.PostCall.Connection))
                return _agent.PostCall.Connection.Trim();
            return string.IsNullOrWhiteSpace(_agent.CallHistory.Connection) ? "Data" : _agent.CallHistory.Connection.Trim();
        }
    }

    private static string ReviewSql(string view, string analysis, string where) => $"""
        SELECT TOP (8000) v.CallSid, CONVERT(varchar(33), v.StartedAt, 127) AS StartedAt, v.CallerNumber, v.EndFlow, v.Intent, v.Outcome, v.LeadPriority, v.NeedsHuman, v.NeedsHumanReason, v.Summary, JSON_VALUE(a.Analytics, '$.review.customer.name') AS CustomerName
        FROM {SqlGuard.QuoteTable(view)} v
        INNER JOIN {SqlGuard.QuoteTable(analysis)} a ON a.CallSid = v.CallSid
        WHERE {where} AND (v.NeedsHuman = 1 OR LOWER(ISNULL(v.Outcome, '')) LIKE '%callback%' OR LOWER(ISNULL(v.Intent, '')) LIKE '%callback%' OR LOWER(ISNULL(v.LeadPriority, '')) = 'high' OR v.RequestSaved = 1)
        ORDER BY v.StartedAt DESC
        """;

    private async Task<(bool Ok, IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows)> SelectRequestsAsync(string where, IReadOnlyDictionary<string, string?> values, int max, CancellationToken ct)
    {
        var history = _agent.CallHistory.Table?.Trim() ?? "";
        var analysis = _agent.PostCall.Analysis.Table?.Trim() ?? "";
        if (!SqlGuard.IsTableName(history) || !SqlGuard.IsTableName(analysis))
            return (true, []);
        var sql = $"""
            SELECT TOP (8000) h.CallSid, CONVERT(varchar(33), h.StartedAt, 127) AS StartedAt, h.CallerNumber, h.EndFlow
            FROM {SqlGuard.QuoteTable(history)} h
            WHERE {where} AND h.RequestSaved = 1 AND NOT EXISTS (SELECT 1 FROM {SqlGuard.QuoteTable(analysis)} a WHERE a.CallSid = h.CallSid)
            ORDER BY h.StartedAt DESC
            """;
        return await SelectAsync("lead board requests", sql, values, max, ct);
    }

    private async Task<(bool Ok, IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows)> SelectAsync(string name, string sql, IReadOnlyDictionary<string, string?> values, int max, CancellationToken ct)
    {
        var result = await _data.QueryAsync(new DataQuery(name, ReviewConnection, sql, max, 20, MaxCellChars: 2000), values, "dashboard", ct);
        return result.Ok ? (true, result.Rows) : (false, []);
    }

    private async Task<Dictionary<string, string>?> StatusesAsync(IEnumerable<string> callSids, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Enabled)
            return map;
        var all = callSids.Where(sid => !string.IsNullOrWhiteSpace(sid)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var table = SqlGuard.QuoteTable(_options.Table.Trim());
        for (var i = 0; i < all.Count; i += 200)
        {
            var slice = all.Skip(i).Take(200).ToList();
            var (clause, values) = InList("CallSid", slice, "s");
            var result = await _data.QueryAsync(new DataQuery("lead board status", Connection, $"SELECT CallSid, Status FROM {table} WHERE {clause}", slice.Count, 10, MaxCellChars: 40), values, "dashboard", ct);
            if (!result.Ok)
                return null;
            foreach (var row in result.Rows)
            {
                var sid = Cell(row, "CallSid");
                var status = Normalize(Cell(row, "Status"));
                if (sid is not null && status is not null)
                    map[sid] = status;
            }
        }
        return map;
    }

    private static void Add(Dictionary<string, LeadBoardCall> bySid, LeadBoardCall? call)
    {
        if (call is null || bySid.ContainsKey(call.CallSid))
            return;
        bySid[call.CallSid] = call;
    }

    private static LeadBoardCall? ToReview(IReadOnlyDictionary<string, string?> row)
    {
        var sid = Cell(row, "CallSid");
        if (sid is null)
            return null;
        var needsHuman = Yes(Cell(row, "NeedsHuman"));
        var outcome = Cell(row, "Outcome");
        var intent = Cell(row, "Intent");
        var priority = Cell(row, "LeadPriority");
        var qualifies = LeadBoard.IsReviewLead(needsHuman, outcome, intent, priority);
        var reason = LeadBoard.ReasonFor(qualifies, needsHuman, Cell(row, "NeedsHumanReason"), Cell(row, "Summary"), intent, Cell(row, "EndFlow"));
        var badge = LeadBoard.BadgeFor(qualifies, priority);
        var when = Cell(row, "StartedAt");
        return new LeadBoardCall(sid, Cell(row, "CallerNumber"), ParseWhen(when), when, Cell(row, "CustomerName"), reason, badge);
    }

    private static LeadBoardCall? ToRequest(IReadOnlyDictionary<string, string?> row)
    {
        var sid = Cell(row, "CallSid");
        if (sid is null)
            return null;
        var when = Cell(row, "StartedAt");
        return new LeadBoardCall(sid, Cell(row, "CallerNumber"), ParseWhen(when), when, null, LeadBoard.RequestReason(Cell(row, "EndFlow")), "request");
    }

    private static List<string> PhoneForms(IEnumerable<string?> phones)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var phone in phones)
        {
            if (LeadBoard.PhoneKey(phone) is not { } digits)
                continue;
            forms.Add(phone!.Trim());
            forms.Add(digits);
            forms.Add("+" + digits);
        }
        return forms.ToList();
    }

    private static (string Clause, Dictionary<string, string?> Values) InList(string column, IReadOnlyList<string> values, string prefix)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var name = prefix + i.ToString(CultureInfo.InvariantCulture);
            names.Add("@" + name);
            map[name] = values[i];
        }
        return ($"{column} IN ({string.Join(", ", names)})", map);
    }

    private static bool Yes(string? value) => value is "yes" or "1" or "true";

    private static DateTimeOffset? ParseWhen(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    private static string? Cell(IReadOnlyDictionary<string, string?> row, string key) =>
        row.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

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
