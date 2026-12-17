using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Application.Calendar;
using IVRAgent.Voice.Phone;
using IVRAgent.Voice.Flows;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// What running one tool produced: the JSON GPT is given back, a short line for the log, and whether GPT must
// get another turn to say something about it (a result it has to relay) or may be done (it already spoke).
// Ok false: the tool refused (Error says why), so GPT has to deal with it
public sealed record ToolOutcome(string ResultJson, string LogLine, bool AlwaysFollowUp, bool Ok = true, string? Error = null);

public sealed record HandoffOutcome(bool Ok, string ResultJson, string LogLine);

// The brain implements this: it owns the flow, so it is the one that can switch to another
public interface IHandoffTarget
{
    HandoffOutcome HandOff(string to);
}

// The things GPT can DO on a call, built from the flow of the moment (so a flow with other fields or hand-offs
// gets other tools, and the C# knows no business):
//
//   save_info(field, value)         store a detail the caller gave (validated)            [flow has fields]
//   read_back()                     the summary to read back (needs every required detail) [flow has fields and confirmBefore]
//   submit_request(caller_confirmed) save the REQUEST for the team                          [flow has fields]
//   take_message(message)           save a message for the team
//   hand_off(to)                    switch to another flow, carrying chosen details        [flow has hand-offs]
//   end_call(reason)                end the call after the goodbye has been spoken
//
// Each result tells GPT exactly what it may say next, and each tool checks its own rules in code, so a wrong call
// is refused rather than trusted. The model books nothing: the time of a meeting is checked by the application (the system lookup check_slot, against the calendar and the
// opening hours), set in the request by the system, and called "scheduled" only after the calendar accepted the event (BookSavedAsync); the success result of submit_request
// says it is a request, and ClaimGuard backs that up for everything the model writes.
public sealed partial class BrainTools
{
    private readonly Flow _flow;
    private readonly CallMemory _memory;
    private readonly ISubmissionStore _submissions;
    private readonly string _callSid;
    private readonly IHandoffTarget _handoffs;
    private readonly Func<string>? _callerWords;
    private readonly Func<string>? _latestCallerWords;
    private readonly IDataAccess? _data;
    private readonly CallContext _context;
    private readonly LookupState _lookups;
    private readonly IMeetingScheduler? _scheduler;
    private readonly FlowSave? _messageSave;

    // A time the application accepted for a meeting (check_slot): set by the lookup's result and read when the request is saved. Said: the caller's own words for it.
    public sealed record SlotState(DateTimeOffset Start, DateTimeOffset End, string Says, string Zone, string Said);
    private SlotState? _slot;
    private SlotAnswer? _answered;      // the last check_slot's answer, taken into the call's memory by ApplyLookupEffects (under the brain's lock)
    private string? _answeredSaid;
    private volatile IReadOnlyList<SlotChoice> _offered = [];   // the free times the last check offered the caller (empty once a time is accepted)
    private SlotChoice? _acceptedChoice;                         // the time the last check accepted, in the calendar's day and clock
    private Task<InsertResult>? _pendingSave;

    // The free times the caller was last offered, and the flow's check_slot query (null when the flow has none): a time the caller picks from them is checked by the system
    public IReadOnlyList<SlotChoice> OfferedTimes => _offered;
    public FlowQuery? SlotQuery => _scheduler is null ? null : _flow.Queries.FirstOrDefault(q => SystemQueries.IsKnown(q.System));

    // callerWords: what the caller said in their last two turns. When given, save_info refuses a value the caller did
    // not say (see Grounding); without it nothing is checked.
    // latestCallerWords: only the caller's latest message. When given, a TEXT detail must come from it (the "structured" mode saves
    // in the same request as the answer, so the latest message is the right place; an older one is GPT reusing words, as when
    // "book a live demo" was saved as a preferred time). Phone numbers and emails may still be spread over the last two turns.
    // data / context: the database the flow's queries and save run on, and what the call knows (numbers). Without data a flow's
    // lookups and database save are simply not available.
    public BrainTools(Flow flow, CallMemory memory, ISubmissionStore submissions, string callSid, IHandoffTarget handoffs, Func<string>? callerWords = null,
        Func<string>? latestCallerWords = null, IDataAccess? data = null, CallContext? context = null, LookupState? lookups = null, IMeetingScheduler? scheduler = null,
        FlowSave? messageSave = null)
    {
        _scheduler = scheduler;
        _messageSave = messageSave is { Table.Length: > 0 } ? messageSave : null;   // Agent:MessageSave: where a message is also written as a row
        _lookups = lookups ?? new LookupState();
        _data = data;
        _context = context ?? new CallContext(callSid, callSid, null, null);
        _callerWords = callerWords;
        _latestCallerWords = latestCallerWords;
        _flow = flow;
        _memory = memory;
        _submissions = submissions;
        _callSid = callSid;
        _handoffs = handoffs;
    }

    public bool EndRequested { get; private set; }

    // A sentence of the policy (Data/policy.json): everything the model is told that is wording is data, not code
    private static string T(string key, params (string Name, string? Value)[] values) => Policy.Policy.Current.Text(key, values);

    // A policy sentence as a JSON string literal, to put into a function's JSON schema
    private static string J(string key) => JsonSerializer.Serialize(T(key));

    // "args": an object with ONE named property for each argument of the queries offered now ({"organization": "...", "passcode": "..."}). An argument several
    // queries describe in the same words is described once for all of them ("For quotes_by_status, quotes_by_client: a word of the status"), not once per query.
    private JsonObject ArgsSchema(IReadOnlyList<FlowQuery> offered)
    {
        var props = new JsonObject();
        foreach (var group in offered.SelectMany(q => q.Args.Select(a => (Query: q.Name, Arg: a))).GroupBy(x => x.Arg.Name, StringComparer.OrdinalIgnoreCase))
            props[group.Key] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = T("schemaArgDescription", ("items", string.Join(" ", group.GroupBy(x => x.Arg.Describe.Trim().TrimEnd('.'), StringComparer.Ordinal)
                    .Select(same => T("schemaArgItem", ("query", string.Join(", ", same.Select(x => x.Query))), ("describe", same.Key)))))),
            };
        return new JsonObject { ["type"] = "object", ["description"] = T("schemaArgsObject"), ["properties"] = props };
    }

    // Lookups are offered only when the flow has queries AND there is a database to run them on
    public bool HasLookups => _data is not null && Offered.Any();

    // The queries the model may ask for (a query that recognises the caller from the call runs by itself, at the start)
    private IEnumerable<FlowQuery> Offered => _flow.Queries.Where(q => !q.IsRecognition);

    // What the model may still ask for in its reply: a query without arguments whose rows are already in its prompt is not offered (the schema is read by the model as well as the prompt:
    // when it still listed them, the model asked for the held rows and every question cost a second request, about 1.3 s)
    private List<FlowQuery> OfferedNow()
    {
        var held = _lookups.ForPrompt(LookupState.PromptChars);
        var remembered = _lookups.Remembered;
        return Offered.Where(q => !LookupState.Holds(held, q) && !LookupState.Verified(q, remembered) && !LookupState.CannotRun(_flow, q, _lookups.Known, remembered)).ToList();
    }

    // The words said after a message was passed on, said once a lookup starts, and said before the next question: the flow's own or the default
    public string MessageText(string key) => _flow.Message(key);

    private bool HasFields => _flow.Fields.Count > 0;

    public IReadOnlyList<ToolDefinition> Definitions
    {
        get
        {
            var label = _flow.Completion.Label;
            var tools = new List<ToolDefinition>();

            if (HasFields)
            {
                var fields = JsonSerializer.Serialize(_memory.FieldList);
                tools.Add(new("save_info",
                    T("toolSaveInfo"),
                    """{"type":"object","properties":{"field":{"type":"string","enum":__FIELDS__},"value":{"type":"string","description":__VALUE__}},"required":["field","value"]}"""
                        .Replace("__FIELDS__", fields).Replace("__VALUE__", J("schemaSaveValue"))));

                if (_flow.Completion.ConfirmBefore)
                {
                    tools.Add(new("read_back",
                        T("toolReadBack"),
                        """{"type":"object","properties":{}}"""));
                    tools.Add(new("submit_request",
                        Policy.Policy.Current.Text("toolSubmitConfirm", ("label", label)),
                        """{"type":"object","properties":{"caller_confirmed":{"type":"boolean","description":__CONFIRMED__}},"required":["caller_confirmed"]}""".Replace("__CONFIRMED__", J("schemaCallerConfirmed"))));
                }
                else
                {
                    tools.Add(new("submit_request",
                        Policy.Policy.Current.Text("toolSubmitAuto", ("label", label)),
                        """{"type":"object","properties":{}}"""));
                }
            }

            if (_flow.TakesMessages)   // a flow that takes no message is not offered one (see Flow.TakesMessages)
                tools.Add(new("take_message",
                    Policy.Policy.Current.Text("toolMessage"),
                    """{"type":"object","properties":{"message":{"type":"string","description":__MESSAGE__}},"required":["message"]}""".Replace("__MESSAGE__", J("schemaMessageText"))));

            if (_flow.Handoffs.Count > 0)
            {
                var targets = JsonSerializer.Serialize(_flow.Handoffs.Select(h => h.To));
                var when = string.Join(" ", _flow.Handoffs.Select(h => T("toolHandOffWhen", ("to", h.To), ("when", h.When.Trim().TrimEnd('.')))));
                tools.Add(new("hand_off",
                    T("toolHandOff", ("when", when)),
                    """{"type":"object","properties":{"to":{"type":"string","enum":__TARGETS__}},"required":["to"]}"""
                        .Replace("__TARGETS__", targets)));
            }

            tools.Add(new("end_call",
                T("toolEndCall"),
                """{"type":"object","properties":{"reason":{"type":"string"}}}"""));
            return tools;
        }
    }

    // ── the "structured" reply mode ─────────────────────────────────────────

    // The one function GPT must call every turn (see StructuredReply.cs). "say" comes first so the words are written first.
    public IReadOnlyList<ToolDefinition> ReplyDefinitions
    {
        get
        {
            // The ORDER matters: GPT writes the fields in this order, the code acts on each as soon as it is complete, and "say"
            // is last, so everything that decides whether GPT's words are spoken at all is known before the first word.
            var props = new JsonObject();
            if (HasFields)
            {
                props["save"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = T("schemaSave"),
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["field"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(_memory.FieldList.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()) },
                            ["value"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = new JsonArray("field", "value"),
                    },
                };
                props["submit"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = T(_memory.ConfirmBefore ? "schemaSubmitConfirm" : "schemaSubmitAuto"),
                };
            }
            if (_flow.Handoffs.Count > 0)
            {
                props["hand_off"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray(_flow.Handoffs.Select(h => (JsonNode)JsonValue.Create(h.To)!).ToArray()),
                    ["description"] = T("schemaHandOff", ("items", string.Join(" ", _flow.Handoffs.Select(h => T("schemaHandOffItem", ("to", h.To), ("when", h.When.Trim().TrimEnd('.'))))))),
                };
            }
            var offeredNow = OfferedNow();
            if (HasLookups && offeredNow.Count > 0)
            {
                props["lookup"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = T("schemaLookup", ("items", string.Join(" ", offeredNow.Select(q => T("schemaLookupItem", ("name", q.Name), ("describe", q.Describe.Trim().TrimEnd('.')),
                        ("arguments", string.Join("; ", q.Args.Select(a => T("schemaLookupArgument", ("name", a.Name), ("describe", a.Describe.Trim().TrimEnd('.'))))))))))),
                    ["properties"] = new JsonObject
                    {
                        ["query"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(offeredNow.Select(q => (JsonNode)JsonValue.Create(q.Name)!).ToArray()) },
                        ["args"] = ArgsSchema(offeredNow),
                    },
                    ["required"] = new JsonArray("query"),
                };
            }
            if (_flow.TakesMessages)
                props["message"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = HasLookups
                        ? Policy.Policy.Current.Text("replyMessageOnly")
                        : Policy.Policy.Current.Text("replyMessage"),
                };
            props["end_call"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = T("schemaEndCall"),
            };
            props["say"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = T("schemaSay"),
            };

            var schema = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray("say") };
            return [new ToolDefinition(ReplyArgs.FunctionName, T("toolReply"), schema.ToJsonString())];
        }
    }

    public bool RequestSubmitted => _memory.RequestSubmitted;

    // Every required detail is known and the flow needs no read-back or yes: the request is saved by the system, not by GPT
    public bool AutoSubmitDue => HasFields && !_memory.ConfirmBefore && !_memory.RequestSubmitted && _memory.MissingRequired.Count == 0;

    public bool ReadBackIsDue => _memory.ReadBackDue && _memory.CheckReadBack() is null;

    // The caller said a clear yes to the read-back, as the details are now (CallMemory.YesHeard)
    public bool CallerSaidYes => _memory.YesHeard;

    // The model ends the call while the request has every detail but was never sent (seen live: "Nothing." to "what should I pass on?", and the call ended with the
    // demo time, the name and the company known, and nothing saved): once in a call the details are read back instead, so the caller can still say yes. True: held.
    public bool HoldEndForUnsentRequest()
    {
        if (_endHeld || !HasFields || !_memory.ConfirmBefore || _memory.RequestSubmitted || _memory.MissingRequired.Count > 0)
            return false;
        _memory.ReadBackAgain();
        if (!ReadBackIsDue)
            return false;
        _endHeld = true;
        return true;
    }

    private bool _endHeld;

    // The summary to read, and the read-back counts as made from now (the caller still has to answer in a later turn)
    public string? BeginReadBack()
    {
        if (!ReadBackIsDue)
            return null;
        // after a change the caller hears only what changed, in a flow that has the words for it ("readBackChanged" of each changed field); seen on every demo call that changed a number
        // or a time: all the details were read out twice. Everything again when nothing differs, when more than two details do, or when the caller did not hear the last read-back
        _changesOnly = _memory.ChangedSinceReadBack() is { Count: > 0 and <= 2 } changed && changed.All(name => !string.IsNullOrWhiteSpace(_memory.Field(name)!.ReadBackChanged)) ? changed : null;
        _memory.MarkReadBack();
        _readBacks++;
        _readBackSaidTurn = _memory.Turn;
        return _memory.Summary();
    }

    // A reply was stopped while it was being heard: a read-back said in it (or just before the caller's turn that stopped it) does not count as heard
    public void ReadBackCutOff()
    {
        if (_readBacks > 0 && _memory.Turn - _readBackSaidTurn <= 1)
            _memory.ReadBackNotHeard();
    }

    private int _readBacks;
    private int _readBackSaidTurn;
    private IReadOnlyList<string>? _changesOnly;

    // The words the application itself says (the flow's own, or plain defaults). They are screened like everything spoken.
    public string ReadBackSpeech(string summary)
    {
        var policy = Policy.Policy.Current;
        var changes = _changesOnly;
        _changesOnly = null;
        if (changes is not null)
        {
            var spoken = _memory.SpokenValues();
            summary = string.Join(" ", changes.Select(name => FlowText.Fill(_memory.Field(name)!.ReadBackChanged!, spoken)));
        }
        var lead = changes is not null ? "" : !string.IsNullOrWhiteSpace(_flow.Completion.ReadBackLead)
            ? FlowText.Fill(_flow.Completion.ReadBackLead, _memory.Known)
            : _readBacks <= 1 && !string.IsNullOrWhiteSpace(_flow.Completion.ReadBack) ? ""   // the flow's sentence says it ("So that's ...")
            : policy.Text(_readBacks > 1 ? "readBackAgain" : "readBackFirst");
        var close = !string.IsNullOrWhiteSpace(_flow.Completion.ReadBackClose) ? FlowText.Fill(_flow.Completion.ReadBackClose, _memory.Known) : policy.Text("readBackClose");
        return $"{TakeSlotFreeLine()} {lead} {summary} {close}".Replace("  ", " ").Trim();
    }

    public string ClosingSpeech()
    {
        if (!string.IsNullOrWhiteSpace(_flow.Completion.Closing))
            return FlowText.Fill(_flow.Completion.Closing, _memory.Known);
        // the policy's closing fills {details} from what the caller said, so it names a detail only if the flow has one of that name
        var values = _memory.Known.Select(k => (k.Key, (string?)k.Value)).Concat([("label", (string?)_flow.Completion.Label), ("goodbye", _flow.Completion.EndAfterSave ? Policy.Policy.Current.Text("goodbye") : null)]).ToArray();
        return Policy.Policy.Current.Text("closing", values);
    }

    public ToolOutcome Execute(ToolCall call)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            args = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Fail(call.Name, "the arguments were not valid JSON", always: true);
        }

        // only the tools of this flow exist: a call to any other is an error, as for an unknown name
        if (!Definitions.Any(d => d.Name == call.Name))
            return Fail(call.Name, $"there is no tool called '{call.Name}'", always: true);

        return call.Name switch
        {
            "save_info" => SaveInfo(args),
            "read_back" => ReadBack(),
            "submit_request" => Submit(args),
            "take_message" => TakeMessage(args),
            "hand_off" => HandOff(args),
            "end_call" => EndCall(args),
            _ => Fail(call.Name, $"there is no tool called '{call.Name}'", always: true),
        };
    }

    private ToolOutcome SaveInfo(JsonElement args) => SaveDetail(Text(args, "field"), Text(args, "value"), readBackWithSave: true);

    // Stores one detail the caller gave, after the checks. readBackWithSave (the "tools" mode): the save that completes the
    // details also returns the summary to read and counts as the read-back. In the "structured" mode the brain reads back
    // itself, once per reply, when ReadBackIsDue.
    public ToolOutcome SaveDetail(string field, string value, bool readBackWithSave = false)
    {
        // the time of a meeting is set by the application when it accepts a day and time (check_slot): a time the model saves itself is a time nobody checked
        if (_memory.Field(field) is { Slot: true } timeField)
            return new(Json(new { saved = false, error = T("slotFieldRefused") }), $"save_info({timeField.Name}) refused: only check_slot sets the time", true, false, T("slotFieldRefused"));

        // GPT often sends details it already has: the same value again is not a new detail, it needs no new proof and no new read-back
        if (_memory.Field(field) is { } known && value.Trim().Length > 0 && !_memory.RequestSubmitted
            && _memory.Known.TryGetValue(known.Name, out var existing) && SameValue(known, existing, value))
            return new(Json(new { saved = true, field = known.Name, value = existing, unchanged = true, known = _memory.Known, still_needed = _memory.MissingRequired }),
                $"save_info({known.Name}) unchanged", false);

        // a value GPT made up (or its own question) is not stored: it must be backed by what the caller said
        if (_callerWords is not null && _memory.Field(field) is { } asked && value.Trim().Length > 0
            && Grounding.Check(asked, value, WordsFor(asked)) is { Ok: false } ungrounded)
        {
            // for a detail that is ALREADY known this is GPT repeating or rewording it, not a new claim: keep what is known and
            // go on (a real correction is something the caller just said, so it passes the check above)
            if (_memory.Known.TryGetValue(asked.Name, out var kept) && !_memory.RequestSubmitted)
                return new(Json(new { saved = true, field = asked.Name, value = kept, unchanged = true, ignored = "the caller did not say that: the known value stays", known = _memory.Known, still_needed = _memory.MissingRequired }),
                    $"save_info({asked.Name}) ignored: not what the caller said, the known value stays", false);

            var seen = asked.Kind.Equals("phone", StringComparison.OrdinalIgnoreCase) ? PhoneMask.Mask(value) : value;
            return new(Json(new { saved = false, error = ungrounded.Reason }),
                $"save_info({asked.Name}) refused, the caller did not say it: \"{seen}\"", true, false, ungrounded.Reason);
        }

        var outcome = _memory.Save(field, value);
        if (!outcome.Ok)
            return new(Json(new { saved = false, error = outcome.Error }), $"save_info({field}) refused: {outcome.Error}", true, false, outcome.Error);

        var def = _memory.Field(field)!;
        var shown = def.Kind.Equals("phone", StringComparison.OrdinalIgnoreCase) ? PhoneMask.Mask(outcome.Stored) : outcome.Stored;
        var missing = _memory.MissingRequired;

        // The last required detail (or a changed one) means the read-back is due NOW, in this same reply: GPT gets
        // another round so it goes on to read the details back instead of leaving the caller waiting in silence.
        // Without a read-back (confirmBefore false) it is the submit that is due.
        // The summary to read comes WITH that save, so GPT does not need a round of its own to ask for it (each round
        // costs about a second of the caller's waiting). It counts as the read-back: the caller still has to answer
        // after hearing it, and any later change to a detail makes it due again.
        var readBackDue = _memory.ReadBackDue;
        string? summary = null;
        if (readBackWithSave && readBackDue && _memory.CheckReadBack() is null)
        {
            _memory.MarkReadBack();
            summary = _memory.Summary();
        }
        var submitDue = !_memory.ConfirmBefore && !_memory.RequestSubmitted && missing.Count == 0;
        var result = new Dictionary<string, object?>
        {
            ["saved"] = true,
            ["field"] = def.Name,
            ["value"] = outcome.Stored,
            ["known"] = _memory.Known,
            ["still_needed"] = missing,
        };
        if (summary is not null)
            result["summary_to_read_back"] = summary;
        result["next"] = summary is not null
                ? T("saveNextReadBack")
                : submitDue
                    ? T("saveNextSubmit")
                    : missing.Count == 0
                        ? T("saveNextUnchanged")
                        : T("saveNextAsk", ("missing", missing[0]));
        return new(Json(result), $"save_info({def.Name}=\"{shown}\") ok, still needed: {(missing.Count == 0 ? "nothing" : string.Join(",", missing))}{(summary is null ? "" : ", read-back summary given")}", readBackDue || submitDue);
    }

    private static bool SameValue(FlowField field, string existing, string value) =>
        field.Kind.Equals("phone", StringComparison.OrdinalIgnoreCase)
            ? SpokenNumbers.ToDigits(value) == existing
            : field.Kind.Equals("email", StringComparison.OrdinalIgnoreCase)
                ? value.Trim().Replace(" ", "").Equals(existing, StringComparison.OrdinalIgnoreCase)
                : Plain(value) == Plain(existing);

    // Case, spacing and punctuation do not make a different detail ("Okay, sure." and "okay sure" are the same)
    private static string Plain(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private string WordsFor(FlowField field) =>
        _latestCallerWords is not null && !field.Kind.Equals("phone", StringComparison.OrdinalIgnoreCase) && !field.Kind.Equals("email", StringComparison.OrdinalIgnoreCase)
            ? _latestCallerWords()
            : _callerWords!();

    private ToolOutcome ReadBack()
    {
        if (_memory.CheckReadBack() is { } problem)
            return new(Json(new { ok = false, error = problem, still_needed = _memory.MissingRequired }), $"read_back refused: {problem}", true);

        _memory.MarkReadBack();
        return new(Json(new
        {
            ok = true,
            summary = _memory.Summary(),
            instruction = T("readBackInstruction"),
        }), "read_back ok", true);
    }

    private ToolOutcome Submit(JsonElement args) =>
        SubmitRequest(args.ValueKind == JsonValueKind.Object && args.TryGetProperty("caller_confirmed", out var c) && c.ValueKind == JsonValueKind.True);

    // Saves the request if every gate allows it (all required details, the read-back, the caller's yes, a caller turn since
    // the read-back, nothing changed, once). callerConfirmed is GPT's claim that the caller said yes.
    public ToolOutcome SubmitRequest(bool callerConfirmed)
    {
        var confirmed = !_memory.ConfirmBefore || callerConfirmed;
        var check = _memory.CheckSubmit(confirmed);
        if (!check.Ok)
            return new(Json(new { saved = false, code = check.Code, error = check.Error }), $"submit_request refused ({check.Code})", true, false, check.Error);

        var id = _submissions.Save(_flow.Completion.Kind, _flow.Agent, _callSid, _memory.Known, message: null);
        _memory.MarkSubmitted(id);
        SaveRowInBackground(id);

        // what GPT may say: the flow's own words if it has them, but always that this is a request and not a booking
        var say = Policy.Policy.Current.Text("submittedInstruction", ("label", _flow.Completion.Label));
        if (!string.IsNullOrWhiteSpace(_flow.Completion.Say))
            say += T("submitSayLike", ("text", FlowText.Fill(_flow.Completion.Say, _memory.Known)));
        if (_flow.Completion.EndAfterSave)
        {
            say += T("submitThenGoodbye");
            EndRequested = true;
        }
        return new(Json(new { saved = true, request_id = id, say }), $"submit_request saved {id}", true);
    }

    // The flow's completion.save: the request as one row of a table, written by the common executor. The file in submissions/ is already
    // written, so a database that is down loses nothing: the log says so.
    private void SaveRowInBackground(string requestId)
    {
        if (_flow.Completion.Save is not { } save || _data is null)
            return;
        var columns = new Dictionary<string, object?>();
        foreach (var (column, template) in save.Columns)
            columns[column] = RowValue(template, requestId);
        var data = _data;
        var tag = _context.Tag;
        _pendingSave = Task.Run(() => data.InsertAsync(save.Connection, save.Table, columns, tag, CancellationToken.None));   // the executor logs the result and never throws; a request with a checked time waits for it (BookSavedAsync)
    }

    // A message taken on the call, as one row of Agent:MessageSave's table (dbo.AgentRequest): the file in submissions/ is already written, so a database that
    // is down loses nothing (the executor logs it and never throws). The caller's answer does not wait for it.
    private void SaveMessageRowInBackground(string messageId, string message)
    {
        if (_messageSave is not { } save || _data is null)
            return;
        var columns = new Dictionary<string, object?>();
        foreach (var (column, template) in save.Columns)
            columns[column] = RowValue(template, messageId, message);
        var data = _data;
        var tag = _context.Tag;
        _ = Task.Run(() => data.InsertAsync(save.Connection, save.Table, columns, tag, CancellationToken.None));
    }

    // One value of the row: text with {placeholders}; one placeholder alone keeps its type ({now}) and is NULL when there is nothing. message: {message}, for a message's row.
    private object? RowValue(string template, string requestId, string? message = null)
    {
        object? Resolve(string name) => name.ToLowerInvariant() switch
        {
            "message" when message is not null => message,
            "kind" => _flow.Completion.Kind,
            "flow" => _flow.Agent,
            "requestid" => requestId,
            "now" => DateTime.UtcNow,
            // the checked time of a meeting (empty when the call has none): the moments in UTC, the zone they were spoken in, the caller's own words, and whether the calendar is to be asked
            "slot_start_utc" => _slot?.Start.UtcDateTime,
            "slot_end_utc" => _slot?.End.UtcDateTime,
            "slot_zone" => _slot?.Zone,
            "slot_said" => _slot?.Said ?? (_flow.Fields.FirstOrDefault(f => f.Slot) is { } slotField && _memory.Known.TryGetValue(slotField.Name, out var words) ? words : null),
            "sync_status" => _slot is null ? "none" : "pending",
            _ when CallContext.SecretNames.Contains(name, StringComparer.OrdinalIgnoreCase) => null,   // never written into a row
            _ when _context.Value(name) is { } fromCall => fromCall,
            _ when _memory.Known.TryGetValue(name, out var known) => known,
            _ => _lookups.TryGet(name, out var recognised) ? recognised : null,   // what the number on file or a verification gave (known_user_id ...)
        };

        var whole = System.Text.RegularExpressions.Regex.Match(template ?? "", @"^\{([^{}]*)\}$");
        if (whole.Success)
            return Resolve(whole.Groups[1].Value);
        return System.Text.RegularExpressions.Regex.Replace(template ?? "", @"\{([^{}]*)\}", m => Resolve(m.Groups[1].Value)?.ToString() ?? "");
    }

    // ── messages, hand-offs and the end of the call (the lookups are in BrainTools.Lookups.cs) ──

    private ToolOutcome TakeMessage(JsonElement args) => TakeMessageText(Text(args, "message"));

    // The messages already passed on in this call (compared ignoring case and punctuation): GPT sometimes sets "message" again
    // in every reply, which would save the same message again and say "I've passed it on" again
    private readonly HashSet<string> _messagesTaken = new();

    public bool MessageAlreadyTaken(string text) => _messagesTaken.Contains(Plain(text));

    // askedFor: the application itself offered to take it (the new main menu), whatever the flow file says
    public ToolOutcome TakeMessageText(string text, bool askedFor = false)
    {
        var message = text.Trim();
        if (!_flow.TakesMessages && !askedFor)   // the tool is not offered to such a flow: a call of it anyway is refused
            return new(Json(new { saved = false, error = "this assistant takes no messages: say what you can help with instead" }), "take_message refused: the flow takes no message", true, false, "the flow takes no message");
        if (message.Length == 0)
            return new(Json(new { saved = false, error = "the message was empty" }), "take_message refused: empty", true, false, "the message was empty");
        if (!_messagesTaken.Add(Plain(message)))
            return new(Json(new { saved = true, unchanged = true, say = T("messageAlreadyTaken") }),
                "take_message unchanged (already passed on)", true);

        var kept = message.Length <= 500 ? message : message[..500];
        var id = _submissions.Save("message", _flow.Agent, _callSid, _memory.Known, kept);
        SaveMessageRowInBackground(id, kept);
        return new(Json(new
        {
            saved = true,
            request_id = id,
            say = Policy.Policy.Current.Text("messageInstruction"),
        }), $"take_message saved {id}", true);
    }

    private ToolOutcome HandOff(JsonElement args)
    {
        var result = _handoffs.HandOff(Text(args, "to"));
        return new(result.ResultJson, result.LogLine, true);
    }

    private ToolOutcome EndCall(JsonElement args) => EndCallNow(Text(args, "reason"));

    public ToolOutcome EndCallNow(string reason)
    {
        EndRequested = true;
        return new(Json(new { ending = true, note = T("endCallNote") }),
            $"end_call({reason})", false);
    }

    private static ToolOutcome Fail(string tool, string error, bool always) =>
        new(Json(new { error }), $"{tool} failed: {error}", always, false, error);

    private static string Text(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()
            : "";

    // Not HTML: apostrophes and non-ASCII letters stay readable for GPT instead of becoming ' escapes
    private static readonly JsonSerializerOptions ResultJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Json(object value) => JsonSerializer.Serialize(value, ResultJson);
}
