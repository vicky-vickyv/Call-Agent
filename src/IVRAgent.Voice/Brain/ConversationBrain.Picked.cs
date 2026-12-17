using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Application.Calendar;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// A time the caller picks from the free times just offered ("nine thirty please", "the first one"), or a new time instead of the one already set ("change it to twelve
// thirty"), is checked by the SYSTEM before the model is asked, the way a typed passcode is (ConversationBrain.Typed.cs): the result goes into the model's request as if
// the model had asked for check_slot itself. Seen in the scripted calls of 2026-11-03: the caller picked an offered time and the model answered "I still need the exact
// day and time" without checking it; and "change the time to twelve thirty" got "let me check that time", no check, and the old time saved at the next yes.
public sealed partial class ConversationBrain
{
    private sealed record PickedOutcome(IReadOnlyList<ChatMessage> Seed, string Key);

    // Null: the caller picked none of the offered times (the normal request follows)
    private async Task<PickedOutcome?> TryPickedSlotAsync(BrainReply reply, CancellationToken ct)
    {
        BrainTools tools;
        BrainTools.LookupPlan plan;
        LookupRequest request;
        string why;
        lock (_gate)
        {
            tools = _tools;
            if (tools.SlotQuery is not { } query)
                return null;
            if (_history.Count == 0 || _history[^1] is not { Role: "user" } latest || KeypadText.IsTyped(latest.Content))
                return null;
            // one of the times just offered, or a new time instead of the one already set ("change it to twelve thirty")
            var picked = SpokenTime.Pick(latest.Content, tools.OfferedTimes);
            (string Day, string Time)? chosen = picked is not null ? (picked.Day, picked.Time) : tools.ChangedTime(latest.Content);
            if (chosen is not { } slot)
                return null;
            why = picked is not null ? "the caller picked one of the offered times" : "the caller asked for another time than the one set";
            var args = new Dictionary<string, string> { ["day"] = slot.Day, ["time"] = slot.Time };
            if (query.Args.Any(a => a.Name.Equals("said", StringComparison.OrdinalIgnoreCase)))
                args["said"] = latest.Content;
            request = new LookupRequest(query.Name, args);
            plan = tools.PrepareLookup(request);
        }
        if (!plan.Runs)
            return null;
        return await RunForModelAsync(tools, plan, request, reply, why, Policy.Policy.Current.Text("roundLookupResult"), null, tools.ApplyLookupEffects, ct);   // an accepted time is taken into the call's memory
    }

    // Runs a lookup the SYSTEM decided on, before the model is asked, and gives it to the model as if it had asked for it: its request holds the lookup and the result,
    // with the instruction for it. traceNote, when given, is added to the call record's line for it. afterRun runs under the brain's lock once the lookup has answered.
    private async Task<PickedOutcome> RunForModelAsync(BrainTools tools, BrainTools.LookupPlan plan, LookupRequest request, BrainReply reply, string why, string instruction,
        string? traceNote, Action? afterRun, CancellationToken ct)
    {
        _logger.LogInformation("TOOL [{Tag}] {Why}: checked by the system as lookup {Query}", _tag, why, request.Query);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        LookupState lookups;   // of the flow that asked, whatever the call is in when the answer comes
        lock (_gate)
            lookups = _lookups;
        var (resultJson, logLine) = await TimedLookupAsync(tools.RunLookupAsync(plan, ct), reply, started, plan);
        _logger.LogInformation("TOOL [{Tag}] {Log}", _tag, logLine);
        reply.Tools.Add(new ToolTrace("lookup", BrainTools.Json(new { query = request.Query, args = request.Args.Keys }), resultJson, traceNote is null ? logLine : $"{logLine} ({traceNote})"));
        if (afterRun is not null)
        lock (_gate)
                afterRun();
        lookups.AddFacts(NumberGuard.FactsIn(resultJson));
        lookups.AddWords(NameWatch.WordsIn(resultJson));

        var callArgs = JsonSerializer.Serialize(new { lookup = new { query = request.Query, args = request.Args.Select(a => new { name = a.Key, value = a.Value }) }, say = "" });
        var call = new ToolCall("call_system_1", ReplyArgs.FunctionName, callArgs);
        var result = new JsonObject
        {
            ["saved"] = new JsonArray(),
            ["refused"] = new JsonArray(),
            ["spoken_to_the_caller_so_far"] = "",
            ["instruction"] = instruction + " " + Policy.Policy.Current.Text("roundHeardNote"),
            ["lookup"] = JsonNode.Parse(resultJson),
        };
        return new PickedOutcome([ChatMessage.AssistantCalling("", [call]), ChatMessage.ToolResult(call.Id, result.ToJsonString())], BrainTools.LookupKey(request));
    }
}
