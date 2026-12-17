using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// The "lean" reply mode (Flow.ReplyMode = "lean", FlowLean).
//
//   the caller's turn -> the flow's short prompt + the whole conversation (with earlier tool calls and their results) -> the model writes plain text, or calls a tool:
//     a verifying query of the flow (by its name, with its arguments)          until the caller is verified
//     a template: one of the flow's queries, by its name, with its values       once the caller may ask it (verified)
//     the standard tools (take_message, hand_off, end_call ...)
//   -> the results go back to it, up to FlowLean.MaxRounds rounds; the last round has no tools, so it must answer.
//
// THE RULE (the owner's, 26 Nov 2026): the model never writes or assembles a query. Every query is a template in the flow; the model only names one and gives the values
// of its arguments, which are checked (BrainTools.PrepareLookup: a choice, a number in range, words, a period) and bound as SQL parameters. The arithmetic of an answer
// (totals, ratios, differences) is the application's (TemplateAnswer).
//
// Kept from the other modes: a typed passcode is checked by the system (ConversationBrain.Typed.cs) and, when it verifies, the flow's typedAnswer line is said without the
// model; "let me check that" is said while a lookup runs; every sentence goes through the claim guard, and a figure the model says must be one a result gave (NumberGuard).
public sealed partial class ConversationBrain
{
    private List<ChatMessage>? _leanTrail;   // the tool calls and results of the reply being spoken: they join the conversation with its words (CommitReply)

    // ── the prompt ───────────────────────────────────────────────────────────

    // The conditions of the lean prompt (FlowLean.Conditions) as the call is now. Under the brain's lock.
    private HashSet<string> LeanState()
    {
        var state = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_lookups.Known.Count > 0)
            state.Add("known");
        if (_lookups.Remembered.Count > 0)
            state.Add("verified");
        if (VerifyingQueries().Any(q => _lookups.Misses(q.AttemptGroup ?? q.Name) >= q.MaxAttempts))
            state.Add("locked");
        return state;
    }

    private static bool Holds(IEnumerable<string> when, HashSet<string> state) => when.All(w => w.StartsWith('!') ? !state.Contains(w[1..]) : state.Contains(w));

    private IEnumerable<FlowQuery> VerifyingQueries() => _flow.Queries.Where(q => q.Remember.Count > 0 && !q.IsRecognition);

    // The flow's templates the model may name now: not a number check, not the verification, not one that cannot run in this call, and only once verified when it needs
    // a value the verification gives. Under the brain's lock.
    private IEnumerable<FlowQuery> TemplatesNow()
    {
        var remembered = _lookups.Remembered;
        var verifiedValues = VerifyingQueries().SelectMany(q => q.Remember.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _flow.Queries.Where(q => q.Offer && !q.IsRecognition && q.Remember.Count == 0 && !q.IsSystem
            && !LookupState.CannotRun(_flow, q, _lookups.Known, remembered)
            && SqlGuard.Parameters(q.Sql).All(p => !verifiedValues.Contains(p) || remembered.ContainsKey(p)));
    }

    [GeneratedRegex(@"\{(rows|count):([A-Za-z0-9_]+)\}|\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex LeanPlaceholder();

    // The flow's prompt for the state the call is in. Under the brain's lock.
    private string LeanPrompt()
    {
        var state = LeanState();
        var lines = new List<string>();
        foreach (var part in _flow.Lean?.Prompt ?? [])
            if (Holds(part.When, state))
                lines.AddRange(part.Lines);
        return LeanPlaceholder().Replace(string.Join("\n", lines), m =>
        {
            if (m.Groups[1].Success)
            {
                var rows = _lookups.RowsOf(m.Groups[2].Value);   // what the verification fetched (onVerified)
                return m.Groups[1].Value == "count"
                    ? rows.Count.ToString(CultureInfo.InvariantCulture)
                    : rows.Count == 0 ? "none" : string.Join("; ", rows.Select(r => string.Join(", ", r.Where(c => !string.IsNullOrWhiteSpace(c.Value))
                        .Select(c => r.Count == 1 ? TemplateAnswer.Spoken(c.Value) : $"{c.Key} {TemplateAnswer.Spoken(c.Value)}"))));
            }
            var name = m.Groups[3].Value;
            return name.ToLowerInvariant() switch
            {
                "persona" => _flow.Persona.Name,
                "organization" => _flow.Organization,
                "today" => _scheduler is { Available: true } ? _scheduler.Today() : DateTime.Now.ToString("dddd, MMMM d, yyyy", CultureInfo.InvariantCulture),
                _ when CallContext.SecretNames.Contains(name, StringComparer.OrdinalIgnoreCase) => "",
                _ => _lookups.Known.TryGetValue(name, out var known) ? known : _lookups.TryGet(name, out var remembered) ? remembered : "",
            };
        });
    }

    // ── the tools ────────────────────────────────────────────────────────────

    // A query as a tool: its name, what it finds, and its arguments with the kind of value each takes. Only values: there is no SQL in it.
    private static ToolDefinition QueryTool(FlowQuery query)
    {
        var props = new JsonObject();
        foreach (var arg in query.Args)
        {
            var schema = new JsonObject { ["description"] = arg.Describe };
            if (arg.Choices.Count > 0)
            {
                schema["type"] = "string";
                schema["enum"] = new JsonArray(arg.Choices.Select(c => (JsonNode)c).ToArray());
            }
            else if (arg.Since)
            {
                schema["type"] = "string";
                schema["enum"] = new JsonArray(FlowQueryArg.Periods.Select(c => (JsonNode)c).ToArray());
            }
            else if (arg.Min is not null || arg.Max is not null)
            {
                schema["type"] = "integer";
                if (arg.Min is { } min)
                    schema["minimum"] = min;
                if (arg.Max is { } max)
                    schema["maximum"] = max;
            }
            else
                schema["type"] = "string";
            props[arg.Name] = schema;
        }
        return new ToolDefinition(query.Name, query.Describe, new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray(query.Args.Where(a => a.Default is null).Select(a => (JsonNode)a.Name).ToArray()),
        }.ToJsonString());
    }

    // What the model may call now. Under the brain's lock.
    private List<ToolDefinition> LeanDefinitions()
    {
        var tools = new List<ToolDefinition>();
        if (_lookups.Remembered.Count == 0)
            foreach (var query in VerifyingQueries())
                if (_lookups.Misses(query.AttemptGroup ?? query.Name) < query.MaxAttempts && !LookupState.NeedsUnknown(_flow, query, _lookups.Known))
                    tools.Add(QueryTool(query));
        tools.AddRange(TemplatesNow().Select(QueryTool));
        var messages = Holds(_flow.Lean?.MessagesWhen ?? [], LeanState());
        tools.AddRange(_tools.Definitions.Where(d => messages || d.Name != "take_message"));
        return tools;
    }

    // The request the lean mode makes now (also what PreviewRequest must equal). Under the brain's lock.
    private List<ChatMessage> LeanMessages(IReadOnlyList<ChatMessage> history, IReadOnlyList<ChatMessage> thisReply) =>
        [ChatMessage.System(LeanPrompt()), .. history, .. thisReply];

    // ── a reply ──────────────────────────────────────────────────────────────

    private async IAsyncEnumerable<string> RespondLeanAsync(BrainReply reply, [EnumeratorCancellation] CancellationToken ct)
    {
        var spoken = new StringBuilder();
        var screen = new ReplyScreen();
        var state = new SpeechState();
        var trail = new List<ChatMessage>();
        var finished = false;
        lock (_gate)
        {
            _leanTrail = null;
            var lastCaller = _history.LastOrDefault(m => m.Role == "user")?.Content;
            state.CallerFigures = CallerFigures();
            _logger.LogInformation("BRAIN [{Tag}] turn state ({Flow}, lean): {State}", _tag, _flow.Agent, string.Join(", ", LeanState().DefaultIfEmpty("not known")));
            if (_lookups.Remembered.Count > 0)
            {
                _lookups.AddFacts([0m, 1m, 2m, 3m]);   // "the first three", "none": the counts the flow's own way of speaking uses
                if (!KeypadText.IsTyped(lastCaller))
                    _lookups.AddFacts(NumberGuard.NumbersIn(lastCaller ?? ""));   // a figure the caller said ("the last 30 days") may be said back
            }
        }

        // a typed passcode is checked, and answered when it verifies, by the system (ConversationBrain.Typed.cs)
        if (await TryTypedAnswerAsync(reply, ct) is { } typed)
        {
            if (typed.Line is { } typedLine)
            {
                foreach (var sentence in SentencesOf(typedLine))
                    if (Speak(sentence, reply, screen, state, spoken) is { } safe)
                        yield return safe;
                reply.Text = spoken.ToString().Trim();
                yield break;
            }
            trail.AddRange(typed.Seed);
        }

        int maxRounds;
        lock (_gate)
            maxRounds = Math.Clamp(_flow.Lean?.MaxRounds ?? 4, 1, 10);
        for (var round = 0; round <= maxRounds; round++)
        {
            reply.Rounds = round + 1;
            var chunker = new SentenceChunker(_options.SentenceMinChars);
            var roundText = new StringBuilder();
            IReadOnlyList<ToolCall> calls = [];
            List<ChatMessage> messages;
            IReadOnlyList<ToolDefinition>? definitions;
            lock (_gate)
            {
                messages = LeanMessages(_history, trail);
                definitions = round < maxRounds ? LeanDefinitions() : null;   // the last round has no tools: it must answer
            }

            var requestTs = Stopwatch.GetTimestamp();
            long firstTextMs = -1;
            ChatUsage? usage = null;
            var streamed = false;
            try
            {
                await foreach (var delta in _chat.StreamAsync(messages, definitions, _tag, ct))
                {
                    switch (delta)
                    {
                        case ToolCallsDelta toolCalls:
                            calls = toolCalls.Calls;
                            continue;
                        case UsageDelta reported:
                            usage = reported.Usage;
                            continue;
                        case TextDelta text:
                            if (firstTextMs < 0)
                                firstTextMs = (long)Stopwatch.GetElapsedTime(requestTs).TotalMilliseconds;
                            foreach (var sentence in chunker.Add(text.Text))
                                if (Speak(sentence, reply, screen, state, roundText, modelWords: true) is { } safe)
                                    yield return safe;
                            continue;
                    }
                }
                streamed = true;
            }
            finally
            {
                AddRequestStep(reply, round, requestTs, firstTextMs, usage, streamed);
            }
            if (chunker.Finish() is { } rest && Speak(rest, reply, screen, state, roundText, modelWords: true) is { } safeRest)
                yield return safeRest;
            spoken.Append(roundText);

            if (calls.Count == 0)
            {
                finished = true;   // its words join the conversation as they were heard (CommitReply)
                if (roundText.Length == 0 && Speak(FallbackText, reply, screen, state, spoken) is { } safeFallback)
                    yield return safeFallback;   // it wrote nothing at all: the caller is never left in silence
                // the caller said goodbye and the model answered but did not end the call: it ends after this reply
                else if (CallerIsLeaving(roundText.ToString()))
                {
                    ToolOutcome ended;
                    lock (_gate)
                        ended = _tools.EndCallNow("the caller said goodbye");
                    Trace(reply, "end_call", "{}", ended);
                }
                break;
            }

            // "let me check that" while the data is read, when nothing has been said yet in this reply (once a call, see Agent:CheckingOncePerCall)
            if (state.Sentences == 0 && calls.Any(c => LookupOf(c.Name) is not null) && CheckingLine(state) is { } checking)
                foreach (var sentence in SentencesOf(checking))
                    if (Speak(sentence, reply, screen, state, spoken) is { } safe)
                        yield return safe;

            var results = new List<ChatMessage>();
            var alwaysFollowUp = false;
            var messageTaken = false;
            foreach (var call in calls)
            {
                var (json, log, followUp) = await RunLeanToolAsync(call, reply, ct);
                messageTaken |= call.Name == "take_message" && JsonNode.Parse(json) is JsonObject taken && taken["saved"]?.GetValueKind() == JsonValueKind.True;
                _logger.LogInformation("TOOL [{Tag}] {Log}", _tag, log);
                var verifying = LookupOf(call.Name) is { Remember.Count: > 0 };
                reply.Tools.Add(new ToolTrace(call.Name, verifying ? "{}" : call.ArgumentsJson, json, log));   // a passcode is never kept in the trace
                results.Add(ChatMessage.ToolResult(call.Id, json));
                alwaysFollowUp |= followUp;
            }
            trail.Add(ChatMessage.AssistantCalling(roundText.ToString().Trim(), calls));
            trail.AddRange(results);

            // a message for the team was passed on: the SYSTEM says so, in the flow's own words, and a flow whose message ends the call ends it (the line is the goodbye)
            if (messageTaken)
            {
                string passedOn;
                lock (_gate)
                {
                    passedOn = _tools.MessageText("passedOn");
                    if (_flow.EndAfterMessage)
                        _tools.EndCallNow("a message was passed on");
                }
                foreach (var sentence in SentencesOf(passedOn))
                    if (Speak(sentence, reply, screen, state, spoken) is { } safe)
                        yield return safe;
                finished = true;
                break;
            }
            if ((!alwaysFollowUp && roundText.Length > 0) || EndRequested)
            {
                finished = true;   // it already answered the caller (end_call after the goodbye): nothing left to relay
                if (EndRequested && roundText.Length == 0 && Speak(Goodbye, reply, screen, state, spoken) is { } safeGoodbye)
                    yield return safeGoodbye;   // it ended the call without a word: the flow's goodbye is said
                break;
            }
        }

        if (!finished)
            _logger.LogWarning("BRAIN [{Tag}] the lean reply ended without a final answer", _tag);
        reply.Text = spoken.ToString().Trim();
        lock (_gate)
            _leanTrail = trail;
    }

    // The flow's query of that name (a verifying query or a template), or null for a standard tool
    private FlowQuery? LookupOf(string name)
    {
        lock (_gate)
            return _flow.Queries.FirstOrDefault(q => !q.IsRecognition && q.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    // One tool call of the lean mode: the JSON the model gets, the log line, and whether the model must speak after it
    private async Task<(string Json, string Log, bool FollowUp)> RunLeanToolAsync(ToolCall call, BrainReply reply, CancellationToken ct)
    {
        if (LookupOf(call.Name) is not { } query)
        {
            ToolOutcome outcome;
            lock (_gate)
            {
                if (!LeanDefinitions().Any(d => d.Name == call.Name))
                    return (BrainTools.Json(new { ok = false, error = $"{call.Name} is not available now" }), $"{call.Name} refused: not offered now", true);
                outcome = _tools.Execute(call);
            }
            return (outcome.ResultJson, outcome.LogLine, outcome.AlwaysFollowUp);
        }

        JsonObject args;
        try
        {
            args = JsonNode.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return (BrainTools.Json(new { ok = false, error = "the arguments were not valid JSON" }), $"{call.Name} refused: arguments not JSON", true);
        }
        // only values: each argument as text (a number as its digits); anything that is not a plain value is dropped
        var request = new LookupRequest(query.Name, args.Where(a => a.Value is JsonValue).ToDictionary(a => a.Key, a => a.Value!.ToString(), StringComparer.OrdinalIgnoreCase));

        BrainTools tools;
        bool offered;
        lock (_gate)
        {
            tools = _tools;
            offered = query.Remember.Count > 0 ? _lookups.Remembered.Count == 0 : TemplatesNow().Contains(query);
        }
        if (!offered)
            return (BrainTools.Json(new { ok = false, error = $"{query.Name} is not available now" }), $"{query.Name} refused: not offered now", true);

        // the caller's words become the names the data has (never for a verification: there the value is checked as it was said)
        var names = query.Remember.Count > 0 ? null : await tools.ResolveNamesAsync(request, ct);
        if (names?.Unsure is { } unsure)
            return (unsure, $"{query.Name} not run: {names.Note}", true);
        BrainTools.LookupPlan plan;
        BrainTools.LookupPlan? also;
        lock (_gate)
        {
            plan = tools.PrepareLookup(names is null ? request : new LookupRequest(query.Name, names.Args), fresh: true);
            also = names?.Also is { } words ? tools.PrepareLookup(words, fresh: true) : null;
        }

        if (query.Remember.Count > 0)
        {
            var (json, log) = await TimedLookupAsync(tools.RunLookupAsync(plan, ct), reply, Stopwatch.GetTimestamp());
            lock (_gate)
            {
                _lookups.AddFacts(NumberGuard.FactsIn(json));   // what the verification fetched (onVerified): the overview's figures
                _lookups.AddWords(NameWatch.WordsIn(json));
            }
            return (LeanVerified(json), log, true);
        }

        var (answer, line) = await TimedLookupAsync(tools.RunTemplateAsync(plan, names!.Asked, ct, names, also), reply, Stopwatch.GetTimestamp());
        lock (_gate)
        {
            _lookups.AddFacts(NumberGuard.FactsIn(answer));
            _lookups.AddWords(NameWatch.WordsIn(answer));
        }
        return (answer, line, true);
    }

    // A verification's result as the lean mode gives it: when it verified, the overview line (the typedAnswer line, filled from what the verification fetched) and the
    // flow's own instruction; the rows it fetched are in the prompt from now on, so they are not repeated here
    private string LeanVerified(string resultJson)
    {
        if (JsonNode.Parse(resultJson) is not JsonObject json || json["verified"]?.GetValue<bool>() != true)
            return resultJson;
        lock (_gate)
        {
            json.Remove("their_last_message");
            json.Remove("rows");       // only the user's id: nothing to say
            json.Remove("prefetched");
            if (_flow.TypedAnswer is { } typed && RenderTyped(typed.Say) is { } line)
                json["overview_line"] = line;
            if (_flow.Lean?.Verified is { Length: > 0 } instruction)
                json["instruction"] = instruction;
            return json.ToJsonString();
        }
    }
}
