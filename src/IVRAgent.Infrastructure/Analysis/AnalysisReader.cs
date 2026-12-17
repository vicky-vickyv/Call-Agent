using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;

namespace IVRAgent.Infrastructure.Analysis;

// What the list of reviews can be narrowed by. Every filter is optional; Limit is held between 1 and MaxLimit.
public sealed record AnalysisFilter(DateTimeOffset? From = null, DateTimeOffset? To = null, string? Outcome = null, string? Intent = null, string? Status = null, string? Band = null,
    bool? NeedsHuman = null, int? MinIssues = null, int Limit = 50);

// One review as the screens need it: the flat row, the whole review, what was measured, the checks' notes, the things found, and what it cost
public sealed record AnalysisDetail(IReadOnlyDictionary<string, object?> Call, JsonNode? Review, JsonNode? Measured, JsonNode? Checks, IReadOnlyList<IReadOnlyDictionary<string, object?>> Issues,
    bool HasSecondTranscript, string? PromptVersion, JsonNode? Conversation = null);

// Reads the after-call reviews for whoever shows them (read only: this class never writes). The view, the review table, the issue table and the second-transcript table are the
// settings of Agent:PostCall; none set, nothing to read.
public sealed class AnalysisReader
{
    public const int MaxLimit = 200;

    // The flat columns of the list and of one review, as the view has them. Dates are written out whole (UTC, to the second) instead of the data layer's short form.
    private const string Columns =
        "CallSid, CONVERT(varchar(33), StartedAt, 127) AS StartedAt, CallerNumber, StartFlow, EndFlow, EndedBy, DurationSeconds, RequestSaved, TransferOutcome, TransferSeconds, TotalSeconds, Status, CheckNotes, PromptVersion, " +
        "Intent, Outcome, Sentiment, LeadPriority, NeedsHuman, NeedsHumanReason, Summary, Resolution, ClosureLikelihood, CallerEffort, CallerScore, AssistantScore, OutcomeScore, AssistantBand, AssistantTalkPct, SilencePct, " +
        "LongestGapSeconds, MedianResponseSeconds, AssistantIssues, FactConflicts, RecognitionFlags, Objections, Risks, SensitiveData, Commitments, UnansweredQuestions, " +
        "CallerTurns, AssistantReplies, CallerWords, AssistantWords, KeysPressed, Lookups, HandOffs, GuardReplaced, CutOffReplies, Interruptions, LowConfidenceTurns, AverageFirstAudioMs, SlowestFirstAudioMs, ReviewCostUsd, SecondTranscriptCostUsd, CONVERT(varchar(33), ReviewedAt, 127) + 'Z' AS ReviewedAt";   // stored in UTC, as a datetime2 that carries no zone: the Z says so

    private static readonly string[] NumberSuffixes = ["Score", "Pct", "Seconds", "Usd"];
    private static readonly string[] NumberNames =
    [
        "AssistantIssues", "FactConflicts", "RecognitionFlags", "Objections", "Risks", "SensitiveData", "Commitments", "UnansweredQuestions", "CallerTurns", "AssistantReplies", "CallerWords",
        "AssistantWords", "KeysPressed", "Lookups", "HandOffs", "GuardReplaced", "CutOffReplies", "Interruptions", "LowConfidenceTurns", "AverageFirstAudioMs", "SlowestFirstAudioMs",
    ];
    private static readonly string[] YesNoNames = ["RequestSaved", "NeedsHuman"];

    private readonly IDataAccess _data;
    private readonly PostCallOptions _options;
    private readonly string _connection;

    public AnalysisReader(IDataAccess data, IOptions<AgentOptions> options)
    {
        _data = data;
        _options = options.Value.PostCall;
        _connection = string.IsNullOrWhiteSpace(_options.Connection) ? options.Value.CallHistory.Connection : _options.Connection.Trim();
    }

    public bool Enabled => SqlGuard.IsTableName(_options.Analysis.View) && SqlGuard.IsTableName(_options.Analysis.Table);

    public async Task<(bool Ok, string? Error, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows)> ListAsync(AnalysisFilter filter, CancellationToken ct)
    {
        if (!Enabled)
            return (false, "the reviews are not set up (Agent:PostCall:Analysis)", []);
        var where = new List<string>();
        var values = new Dictionary<string, string?>();
        void Add(string clause, string name, string? value)
        {
            where.Add(clause);
            values[name] = value;
        }
        if (filter.From is { } from) Add("StartedAt >= @from", "from", from.ToString("O", CultureInfo.InvariantCulture));
        if (filter.To is { } to) Add("StartedAt <= @to", "to", to.ToString("O", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(filter.Outcome)) Add("Outcome = @outcome", "outcome", filter.Outcome.Trim());
        if (!string.IsNullOrWhiteSpace(filter.Intent)) Add("Intent = @intent", "intent", filter.Intent.Trim());
        if (!string.IsNullOrWhiteSpace(filter.Status)) Add("Status = @status", "status", filter.Status.Trim());
        if (!string.IsNullOrWhiteSpace(filter.Band)) Add("AssistantBand = @band", "band", filter.Band.Trim());
        if (filter.NeedsHuman is { } need) Add("NeedsHuman = @needsHuman", "needsHuman", need ? "1" : "0");
        if (filter.MinIssues is { } min) Add("(AssistantIssues + FactConflicts + RecognitionFlags) >= @minIssues", "minIssues", min.ToString(CultureInfo.InvariantCulture));

        var limit = Math.Clamp(filter.Limit, 1, MaxLimit);
        var whereSql = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
        // CustomerName is the name that review recorded for this call (review.customer.name). The leads board uses it; a review with none leaves it null.
        var sql = $"SELECT s.*, JSON_VALUE(a.Analytics, '$.review.customer.name') AS CustomerName FROM (SELECT TOP ({limit}) {Columns} FROM {SqlGuard.QuoteTable(_options.Analysis.View)}{whereSql} ORDER BY StartedAt DESC) s INNER JOIN {SqlGuard.QuoteTable(_options.Analysis.Table)} a ON a.CallSid = s.CallSid";
        var result = await _data.QueryAsync(new DataQuery("reviews list", _connection, sql, limit, 10, MaxCellChars: 2000), values, "reviews", ct);
        return result.Ok ? (true, null, result.Rows.Select(Typed).ToList()) : (false, result.Error, []);
    }

    // null: there is no review of this call (or the database could not say: Error then says so)
    public async Task<(AnalysisDetail? Detail, string? Error)> GetAsync(string callSid, CancellationToken ct)
    {
        if (!Enabled)
            return (null, "the reviews are not set up (Agent:PostCall:Analysis)");
        var sid = new Dictionary<string, string?> { ["sid"] = callSid.Trim() };
        var row = await _data.QueryAsync(new DataQuery("review", _connection, $"SELECT {Columns} FROM {SqlGuard.QuoteTable(_options.Analysis.View)} WHERE CallSid = @sid", 1, 10, MaxCellChars: 2000), sid, "reviews", ct);
        if (!row.Ok)
            return (null, row.Error);
        if (row.Rows.Count == 0)
            return (null, null);

        var json = await _data.QueryAsync(new DataQuery("review json", _connection, $"SELECT Analytics FROM {SqlGuard.QuoteTable(_options.Analysis.Table)} WHERE CallSid = @sid", 1, 10, MaxCellChars: 1_000_000), sid, "reviews", ct);
        if (!json.Ok)
            return (null, json.Error);
        JsonNode? analytics = null;
        try { analytics = json.Rows.Count > 0 && json.Rows[0].GetValueOrDefault("Analytics") is { Length: > 0 } text ? JsonNode.Parse(text) : null; }
        catch (JsonException) { /* a row that is not JSON is shown without its review */ }

        var issues = new List<IReadOnlyDictionary<string, object?>>();
        if (SqlGuard.IsTableName(_options.Analysis.IssueTable))
        {
            var found = await _data.QueryAsync(new DataQuery("review issues", _connection,
                $"SELECT Kind, Line, Type, Severity, Text FROM {SqlGuard.QuoteTable(_options.Analysis.IssueTable)} WHERE CallSid = @sid ORDER BY CallAnalysisIssueId", 200, 10, MaxCellChars: 2000), sid, "reviews", ct);
            if (found.Ok)
                issues = found.Rows.Select(r => (IReadOnlyDictionary<string, object?>)r.ToDictionary(p => p.Key, p => (object?)(p.Key == "Line" && int.TryParse(p.Value, out var n) ? n : p.Value))).ToList();
        }

        var hasSecond = false;
        if (SqlGuard.IsTableName(_options.SecondTranscript.Table))
        {
            var second = await _data.QueryAsync(new DataQuery("review second", _connection, $"SELECT TOP (1) CallSid FROM {SqlGuard.QuoteTable(_options.SecondTranscript.Table)} WHERE CallSid = @sid", 1, 10), sid, "reviews", ct);
            hasSecond = second.Ok && second.Rows.Count > 0;
        }

        var call = Typed(row.Rows[0]);
        return (new AnalysisDetail(call, analytics?["review"], analytics?["measured"], analytics?["checks"], issues, hasSecond, analytics?["promptVersion"]?.GetValue<string>(), analytics?["conversation"]), null);
    }

    // The second transcript's lines as saved (a JSON array), or null when the call has none (or no table is set). Error: the database could not say.
    public async Task<(string? Json, string? Error)> GetSecondTranscriptAsync(string callSid, CancellationToken ct)
    {
        if (!SqlGuard.IsTableName(_options.SecondTranscript.Table))
            return (null, null);
        var found = await _data.QueryAsync(new DataQuery("second transcript", _connection, $"SELECT Utterances FROM {SqlGuard.QuoteTable(_options.SecondTranscript.Table)} WHERE CallSid = @sid", 1, 10, MaxCellChars: 1_000_000),
            new Dictionary<string, string?> { ["sid"] = callSid.Trim() }, "reviews", ct);
        if (!found.Ok)
            return (null, found.Error);
        return (found.Rows.Count > 0 && found.Rows[0].GetValueOrDefault("Utterances") is { Length: > 0 } json ? json : null, null);
    }

    // Whether the call has a review: null when the database could not say
    public async Task<bool?> HasReviewAsync(string callSid, CancellationToken ct)
    {
        if (!Enabled)
            return null;
        var found = await _data.QueryAsync(new DataQuery("review exists", _connection, $"SELECT TOP (1) CallSid FROM {SqlGuard.QuoteTable(_options.Analysis.Table)} WHERE CallSid = @sid", 1, 10),
            new Dictionary<string, string?> { ["sid"] = callSid.Trim() }, "reviews", ct);
        return found.Ok ? found.Rows.Count > 0 : null;
    }

    // The data layer hands everything over as text: numbers and yes/no become what they are, so that a screen can sort and count. The caller's number is shown masked (the history keeps it whole).
    public static IReadOnlyDictionary<string, object?> Typed(IReadOnlyDictionary<string, string?> row) =>
        row.ToDictionary(p => p.Key, p => (object?)(
            p.Value is null ? null
            : p.Key == "CallerNumber" ? PhoneMask.Shown(p.Value)
            : YesNoNames.Contains(p.Key) ? (object)(p.Value is "yes" or "1" or "true")
            : (NumberNames.Contains(p.Key) || NumberSuffixes.Any(s => p.Key.EndsWith(s, StringComparison.Ordinal))) && decimal.TryParse(p.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n
            : p.Value));
}
