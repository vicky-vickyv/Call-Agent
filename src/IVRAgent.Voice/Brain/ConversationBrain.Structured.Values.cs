using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// The structured reply's values as they arrive: the saves, the lookup (started at once) and the other fields. Part of the structured reply mode
// (ConversationBrain.Structured.cs).
public sealed partial class ConversationBrain
{
    // A finished top-level value of the reply call: act on it (the saves at once) or remember it for the plan
    private void ApplyValue(Turn turn, string key, string raw, BrainReply reply, SpeechState state, CancellationToken ct)
    {
        if (!turn.Seen.Add(key))
            return;
        switch (key)
        {
            case "lookup": StartLookup(turn, ReplyArgs.ParseLookup(raw), reply, state, ct); break;
            case "save": ApplySaves(turn, ReplyArgs.ParseSave(raw), reply, state); break;
            case "submit": turn.SubmitRequested = ReplyArgs.ParseFlag(raw); break;
            case "hand_off": turn.HandOffTarget = ReplyArgs.ParseTarget(raw); break;
            case "message": turn.Message = ReplyArgs.ParseMessage(raw); break;
            case "end_call": turn.EndCall = ReplyArgs.ParseFlag(raw); break;
        }
    }

    // The model asked for a lookup: work out the query under the lock and start it at once (the database is read while the model goes on
    // writing), so its answer is usually ready when the model has finished
    private void StartLookup(Turn turn, LookupRequest? request, BrainReply reply, SpeechState state, CancellationToken ct)
    {
        if (request is null || turn.Lookup is not null)
            return;

        // The same lookup again, with the same arguments, in the same reply: its answer is already in the conversation. Seen live: the model
        // asked for it four times in a row and each time its own words were dropped, so the caller heard nothing for 12 seconds. It is not run
        // again, and the model's words are spoken.
        var key = BrainTools.LookupKey(request);
        if (!state.LookupKeys.Add(key))
        {
            _logger.LogInformation("TOOL [{Tag}] lookup {Query} asked for again with the same arguments: not run again, the answer is already above", _tag, request.Query);
            return;
        }
        turn.Lookup = request;
        _logger.LogInformation("TOOL [{Tag}] the model asked for lookup {Query} with {Args} (values are never logged)", _tag, request.Query, request.Args.Count == 0 ? "no arguments" : string.Join(", ", request.Args.Keys));
        BrainTools tools;
        BrainTools.LookupPlan plan;
        lock (_gate)
        {
            tools = _tools;
            plan = tools.PrepareLookup(request);
        }
        // The model asked for rows that are already in its prompt (it keeps doing so, schema or not): it wrote its words with them in front of it, so they are spoken as
        // they are and the lookup is not answered in a second request. Seen live: every question after the verification cost two requests (about 1.2 s more).
        // When it wrote no words, the normal path asks it again.
        if (plan.FromMemory)
        {
            _logger.LogInformation("TOOL [{Tag}] {Log}: the rows are in the model's prompt, so its own words are spoken (no second request)", _tag, plan.LogLine);
            turn.HeldLookupIgnored = true;
            turn.HeldResultJson = plan.EarlyResult;
            return;
        }
        // only a lookup that really reads the database counts towards the limit: one answered from what the call already has costs nothing (seen live: three of those
        // and a fourth made the caller hear "Sorry, I had trouble with that" after a correct passcode)
        if (plan.Runs && ++state.Lookups > MaxLookupsPerReply)
        {
            turn.LookupTask = Task.FromResult((BrainTools.Json(new { ok = false, error = "too many lookups in one reply", instruction = Policy.Policy.Current.Text("lookupTooMany") }), "lookup refused: too many in one reply"));
            return;
        }
        turn.LookupRuns = plan.Runs;
        turn.LookupAsksCaller = plan.AsksCaller;
        turn.LookupPlanLog = plan.LogLine;
        turn.LookupTask = TimedLookupAsync(tools.RunLookupAsync(plan, ct), reply, Stopwatch.GetTimestamp(), plan);
    }

    // A lookup as a step of the reply: when it began, how long it took (the database and the code around it), what it was and how many rows it found
    private async Task<(string ResultJson, string LogLine)> TimedLookupAsync(Task<(string ResultJson, string LogLine)> lookup, BrainReply reply, long startTs, BrainTools.LookupPlan? plan = null)
    {
        (string ResultJson, string LogLine) result;
        try
        {
            result = await lookup;
        }
        catch (Exception ex)
        {
            TraceOf(reply)?.AddLookup(new { name = plan?.Source?.Name, ms = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds, outcome = ex is OperationCanceledException ? "cancelled" : "failed" });
            throw;
        }
        // the turn trace: the lookup as run (its values, a passcode hidden) and the whole result
        var trace = TraceOf(reply);
        trace?.AddLookup(new
        {
            name = plan?.Source?.Name, ms = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds, values = plan is null ? null : trace.SafeValues(plan.Source?.Name, plan.Values),
            log = result.LogLine, result = plan?.Source?.Remember.Count > 0 ? "[verification result]" : result.ResultJson,
        });
        int? rows = null;
        try
        {
            if (JsonNode.Parse(result.ResultJson) is JsonObject json)
                rows = json["found"]?.GetValue<int>() ?? (json["rows"] as JsonArray)?.Count;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            // a result of another shape has no row count
        }
        reply.AddStep(new BrainStep("lookup", startTs, (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds, result.LogLine.Length <= 200 ? result.LogLine : result.LogLine[..200], Rows: rows));
        return result;
    }

    private void ApplySaves(Turn turn, IReadOnlyList<ReplyDetail> details, BrainReply reply, SpeechState state)
    {
        turn.Seen.Add("save");
        foreach (var detail in details)
        {
            // the time of a meeting is only set by check_slot: the first try in a reply is refused (and the model told), a repeat in the same reply is dropped, so it cannot loop
            bool timeField;
            lock (_gate)
                timeField = _tools.IsSlotField(detail.Field);
            if (timeField && state.SlotRefused)
            {
                _logger.LogInformation("TOOL [{Tag}] save_info({Field}) ignored: only check_slot sets the time (said once already in this reply)", _tag, detail.Field);
                continue;
            }
            state.SlotRefused |= timeField;
            ToolOutcome outcome;
            lock (_gate)
                outcome = _tools.SaveDetail(detail.Field, detail.Value);
            Trace(reply, "save_info", BrainTools.Json(new { field = detail.Field, value = detail.Value }), outcome);
            if (outcome.Ok)
                turn.Saved.Add(new JsonObject { ["field"] = detail.Field, ["value"] = detail.Value });
            else
                turn.Refused.Add(new JsonObject { ["field"] = detail.Field, ["error"] = outcome.Error });
        }
    }
}
