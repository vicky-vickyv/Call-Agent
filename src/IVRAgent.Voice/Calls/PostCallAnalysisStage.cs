using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;

namespace IVRAgent.Voice.Calls;

// The second stage: the review of the call. It decides whether the call is worth reviewing (a conversation of a minimum length, not a declined or credit-less call, the daily budget
// not used up), measures the recording, asks the model for the structured review, and saves it as one row of the analysis table (the whole JSON and the flat columns, with what the
// review cost). One row per call: a job run twice, or a retry after a lost lease, finds the row and finishes. The outcome kept on the job holds counts, status and cost, never words.
public sealed class AnalysisStage : IPostCallStage
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;
    private readonly CallReviewer _reviewer;
    private readonly PostCallInstructionsFile _instructions;
    private readonly ReviewGate _gate;
    private readonly PostCallSecondTranscriptOptions _secondOptions;
    private readonly PostCallJobs _jobs;
    private readonly IDataAccess _data;
    private readonly PostCallAnalysisOptions _options;
    private readonly ILeadCapture? _leads;
    private readonly ILogger<AnalysisStage> _logger;

    public AnalysisStage(CallStore calls, RecordingStore recordings, CallReviewer reviewer, PostCallInstructionsFile instructions, ReviewGate gate, PostCallJobs jobs, IDataAccess data, IOptions<AgentOptions> options, ILogger<AnalysisStage> logger, ILeadCapture? leads = null)
    {
        _calls = calls;
        _recordings = recordings;
        _reviewer = reviewer;
        _instructions = instructions;
        _gate = gate;
        _secondOptions = options.Value.PostCall.SecondTranscript;
        _jobs = jobs;
        _data = data;
        _options = options.Value.PostCall.Analysis;
        _leads = leads;
        _logger = logger;
    }

    public string Name => PostCallStageNames.Analysis;

    public string? Next => PostCallStageNames.TwilioPrice;

    // On when switched on and a plain table name is set; otherwise the worker does not make this stage's job
    public bool Enabled => _options.Enabled && SqlGuard.IsTableName(_options.Table);

    public async Task<PostCallStageResult> RunAsync(PostCallStageContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sid = context.Job.CallSid;
        var tag = CallTrace.Tag(sid);
        if (!Enabled)
            return Skipped("the review is switched off or has no table (Agent:PostCall:Analysis)");

        if (await ExistsAsync(sid, tag, ct) == true)
        {
            await SyncLeadAsync(sid, ct);
            return Skipped("the call already has a review");
        }

        var saved = _calls.ReadSaved(sid);
        if (saved.Record is not { } record)
            return Skipped("the call's record is not there: " + saved.Problem);

        var why = _gate.WhyNot(record);
        if (why is not null)
        {
            _logger.LogInformation("POSTCALL [{Tag}] analysis skipped: {Why}", tag, why);
            return Skipped(why);
        }

        if (_options.DailyBudgetUsd > 0 && await SpentTodayAsync(tag, ct) is { } spent && spent >= _options.DailyBudgetUsd)
        {
            _logger.LogWarning("POSTCALL [{Tag}] analysis skipped: the reviews of today have cost {Spent} of {Budget} USD", tag, spent, _options.DailyBudgetUsd);
            return Skipped("the daily budget for reviews is used up");
        }

        var measures = MeasureRecording(record, tag);
        var second = await SecondTranscriptAsync(sid, tag, ct);
        var review = await _reviewer.ReviewAsync(record, measures, second, ct);

        ct.ThrowIfCancellationRequested();
        var row = Row(record, review, measures);
        var inserts = new List<RowInsert> { new(_options.Table, row) };
        if (SqlGuard.IsTableName(_options.IssueTable))
        {
            var instructions = _instructions.Current;
            // the part passed to a person has its own lists (their promises become commitments, their problems team issues); they are not there for a call without that part
            var mappings = instructions.Issues.Concat(instructions.TeamPart?.Issues ?? []).ToList();
            inserts.AddRange(IssueRows(sid, (JsonObject)review.Analytics["review"]!, mappings).Select(i => new RowInsert(_options.IssueTable, i)));
        }
        var insert = await _data.InsertAtomicAsync(_jobs.Connection, inserts, tag, ct);
        if (!insert.Ok)
        {
            if (await ExistsAsync(sid, tag, ct) == true)
            {
                await SyncLeadAsync(sid, ct);
                return Skipped("the call already has a review");   // another run saved it between the look and the insert
            }
            throw new InvalidOperationException("the review could not be saved: " + insert.Error);
        }

        _logger.LogInformation("POSTCALL [{Tag}] analysis saved: {Status}, cost {Cost} USD, {Ms} ms", tag, review.Status, review.CostUsd?.ToString(Inv) ?? "?", review.LatencyMs);
        await SyncLeadAsync(sid, ct);
        var result = new JsonObject
        {
            ["v"] = 1, ["status"] = review.Status, ["promptVersion"] = review.PromptVersion, ["model"] = review.Model, ["costUsd"] = review.CostUsd, ["issues"] = inserts.Count - 1, ["secondTranscript"] = second is not null,
            ["tokens"] = new JsonObject { ["in"] = review.PromptTokens, ["cached"] = review.CachedTokens, ["out"] = review.CompletionTokens }, ["ms"] = review.LatencyMs,
        };
        return PostCallStageResult.Done(result.ToJsonString(Compact));
    }

    private async Task SyncLeadAsync(string sid, CancellationToken ct)
    {
        if (_leads is not { Enabled: true })
            return;
        try
        {
            await _leads.SyncCallAsync(sid, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "POSTCALL [{Tag}] the lead was not updated", CallTrace.Tag(sid));
        }
    }

    private CallMeasures? MeasureRecording(CallRecord record, string tag)
    {
        try
        {
            var file = record.Recording?.File is { } name ? Path.Combine(_recordings.Folder, Path.GetFileName(name)) : _recordings.FindFile(record.CallSid);
            if (file is null || !File.Exists(file))
                return null;
            // later streams (the assistant came back after a person was not reached) are measured with the first, when the record says where each started
            var later = record.MoreRecordings.Where(m => m.StartsAtMs > 0).Select(m => (Path: Path.Combine(_recordings.Folder, Path.GetFileName(m.File)), StartsAt: m.StartsAtMs / 1000.0))
                .Where(m => File.Exists(m.Path)).ToList();
            return later.Count == 0 ? RecordingMeasures.Measure(file) : RecordingMeasures.MeasureStreams([(file, record.Recording?.StartsAtMs / 1000.0 ?? 0), .. later]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("POSTCALL [{Tag}] the recording could not be measured ({Error}): the review goes ahead without the numbers", tag, ex.Message);
            return null;
        }
    }

    // The row: the flat columns are copied from the review's JSON, which is stored whole as well
    private static IReadOnlyDictionary<string, object?> Row(CallRecord record, CallReview review, CallMeasures? m)
    {
        var r = (JsonObject)review.Analytics["review"]!;
        string? Text(string path, int max)
        {
            JsonNode? node = r;
            foreach (var part in path.Split('.'))
                node = node?[part];
            return node is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Length <= max ? s : s[..max]) : null;
        }
        byte? Score(string who) => r["indicators"]?[who]?["score"] is JsonValue v && v.TryGetValue<int>(out var s) ? (byte)Math.Clamp(s, 0, 100) : null;

        return new Dictionary<string, object?>
        {
            ["CallSid"] = record.CallSid, ["Status"] = review.Status, ["CheckNotes"] = review.CheckNotes, ["PromptVersion"] = review.PromptVersion,
            ["Model"] = review.Model.Length <= 60 ? review.Model : review.Model[..60], ["Flow"] = review.Flow.Length <= 100 ? review.Flow : review.Flow[..100],
            ["Summary"] = Text("summary", 1000), ["Intent"] = Text("intent.value", 30), ["Outcome"] = Text("outcome.value", 30),
            ["Sentiment"] = Text("caller_experience.sentiment", 10), ["LeadPriority"] = Text("lead_priority.value", 10),
            ["CallerScore"] = Score("caller"), ["AssistantScore"] = Score("assistant"), ["OutcomeScore"] = Score("outcome"),
            ["NeedsHuman"] = r["needs_human"]?["value"] is JsonValue h && h.TryGetValue<bool>(out var need) ? need : null,
            ["NeedsHumanReason"] = Text("needs_human.reason", 300),
            ["IssueCount"] = (r["assistant_review"] as JsonArray)?.Count ?? 0, ["ConflictCount"] = (r["fact_conflicts"] as JsonArray)?.Count ?? 0,
            ["AssistantTalkPct"] = m is null ? null : (byte)m.AssistantTalkPct, ["SilencePct"] = m is null ? null : (byte)m.SilencePct,
            ["LongestGapSeconds"] = m is null ? null : (decimal)m.LongestGapSeconds, ["MedianResponseSeconds"] = m?.MedianResponseSeconds is { } med ? (decimal)med : null,
            ["InputTokens"] = review.PromptTokens, ["CachedTokens"] = review.CachedTokens, ["OutputTokens"] = review.CompletionTokens, ["CostUsd"] = review.CostUsd,
            ["LatencyMs"] = (int)Math.Min(int.MaxValue, review.LatencyMs),
            ["Analytics"] = review.Analytics.ToJsonString(Compact),
        };
    }

    // The second transcript of the call, or null when there is none (it was not needed, or not made, or its table is not set)
    private async Task<IReadOnlyList<SecondLine>?> SecondTranscriptAsync(string sid, string tag, CancellationToken ct)
    {
        if (!SqlGuard.IsTableName(_secondOptions.Table))
            return null;
        var found = await _data.QueryAsync(new DataQuery("second transcript", _jobs.Connection, $"SELECT Utterances FROM {SqlGuard.QuoteTable(_secondOptions.Table)} WHERE CallSid = @sid", 1, 10, MaxCellChars: 500_000),
            new Dictionary<string, string?> { ["sid"] = sid }, tag, ct);
        if (!found.Ok)
            throw new InvalidOperationException("the second transcript could not be read: " + found.Error);   // an attempt that fails is tried again rather than reviewed without it
        return found.Rows.Count > 0 && found.Rows[0].GetValueOrDefault("Utterances") is { Length: > 0 } json ? DeepgramSecondTranscriber.FromJson(json) : null;
    }

    // The rows of the issue table: every entry of the lists the instructions name, as the instructions map its fields
    public static IEnumerable<IReadOnlyDictionary<string, object?>> IssueRows(string sid, JsonObject review, IReadOnlyList<IssueMapping> mappings)
    {
        foreach (var map in mappings)
            foreach (var entry in (At(review, map.Field) as JsonArray ?? []).OfType<JsonObject>())
            {
                if (map.SkipWhen.Any(skip => entry[skip.Key] is JsonValue v && v.ToString() == skip.Value))
                    continue;
                string? Field(string? name) => name is not null && entry[name] is JsonValue v ? v.ToString() : null;
                var text = map.Text.Count == 1 ? Field(map.Text[0]) : string.Join(" | ", map.Text.Select(t => (name: t, value: Field(t))).Where(p => !string.IsNullOrWhiteSpace(p.value)).Select(p => $"{p.name}: {p.value}"));
                yield return new Dictionary<string, object?>
                {
                    ["CallSid"] = sid, ["Kind"] = map.Kind, ["Line"] = Field(map.Line) is { } l && int.TryParse(l, NumberStyles.Integer, Inv, out var line) ? line : null,
                    ["Type"] = Clip(Field(map.Type), 30), ["Severity"] = Clip(Field(map.Severity), 10), ["Text"] = Clip(text, 1000),
                };
            }
        foreach (var row in CodeCheckRows(sid, review))
            yield return row;
    }

    // A node of the review by its path from the root ("team_review.promises"); null when it is not there
    private static JsonNode? At(JsonObject review, string path)
    {
        JsonNode? node = review;
        foreach (var part in path.Split('.'))
            node = (node as JsonObject)?[part];
        return node;
    }

    // The findings of the exact checks in the review (code_checks): each has its own Kind (the check's setting), the check's name as its Type, and its severity
    private static IEnumerable<IReadOnlyDictionary<string, object?>> CodeCheckRows(string sid, JsonObject review)
    {
        foreach (var finding in (review["code_checks"] as JsonArray ?? []).OfType<JsonObject>())
            yield return new Dictionary<string, object?>
            {
                ["CallSid"] = sid, ["Kind"] = Clip(finding["kind"]?.ToString(), 20) ?? "code_check", ["Line"] = finding["line"] is JsonValue l && l.TryGetValue<int>(out var line) ? line : null,
                ["Type"] = Clip(finding["check"]?.ToString(), 30), ["Severity"] = Clip(finding["severity"]?.ToString(), 10), ["Text"] = Clip(finding["text"]?.ToString(), 1000),
            };
    }

    private static string? Clip(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];

    // null: the database could not say
    private async Task<bool?> ExistsAsync(string sid, string tag, CancellationToken ct)
    {
        var found = await _data.QueryAsync(new DataQuery("analysis exists", _jobs.Connection, $"SELECT TOP (1) CallAnalysisId FROM {SqlGuard.QuoteTable(_options.Table)} WHERE CallSid = @sid", 1, 5),
            new Dictionary<string, string?> { ["sid"] = sid }, tag, ct);
        return found.Ok ? found.Rows.Count > 0 : null;
    }

    private async Task<decimal?> SpentTodayAsync(string tag, CancellationToken ct)
    {
        var since = _jobs.Now.UtcDateTime.Date.ToString("yyyy-MM-ddTHH:mm:ss.fff", Inv);
        var found = await _data.QueryAsync(new DataQuery("analysis cost today", _jobs.Connection,
            $"SELECT COALESCE(SUM(CostUsd), 0) AS Spent FROM {SqlGuard.QuoteTable(_options.Table)} WHERE ReviewedAt >= @since", 1, 5),
            new Dictionary<string, string?> { ["since"] = since }, tag, ct);
        return found.Ok && found.Rows.Count > 0 && decimal.TryParse(found.Rows[0].GetValueOrDefault("Spent"), NumberStyles.Number, Inv, out var spent) ? spent : null;
    }

    private static PostCallStageResult Skipped(string why) =>
        PostCallStageResult.Skipped(new JsonObject { ["v"] = 1, ["skipped"] = why }.ToJsonString(Compact));
}
