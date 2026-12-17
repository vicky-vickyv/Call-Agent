using IVRAgent.Application.Options;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using IVRAgent.Application.Calendar;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Knowledge;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

public sealed record ToolTrace(string Name, string ArgumentsJson, string Result, string Log);

public sealed record BrainState(string Flow, IReadOnlyDictionary<string, string> Known, IReadOnlyList<string> StillNeeded,
    bool RequestSubmitted, string? RequestId, bool EndRequested, bool CallerKnown = false, bool Verified = false, int WrongTries = 0, string? CallerName = null);

// One thing the brain did in a reply, for the call's history: a request to the model (round, time to its first words, total time, tokens) or a lookup (what it was,
// how long it took, how many rows). StartTimestamp is Stopwatch.GetTimestamp() when it began; the call turns it into milliseconds of the call.
public sealed record BrainStep(string Name, long StartTimestamp, long DurationMs, string? Detail = null, long? FirstTextMs = null,
    int? PromptTokens = null, int? CachedTokens = null, int? CompletionTokens = null, int? Rows = null, string? Model = null);

// What one reply did, filled in as it is produced
public sealed class BrainReply
{
    // Called once, when GPT's first text arrives and when its first whole sentence is ready (for the timing log)
    public Action? OnFirstText { get; init; }
    public Action? OnFirstSentence { get; init; }

    // Everything said, after the guard; complete once the sentences have all been read
    public string Text { get; internal set; } = "";
    public int Rounds { get; internal set; }
    public List<ToolTrace> Tools { get; } = [];

    // this reply's own trace, and the model streamer that writes into it: a reply that is still running never writes into the next one's
    internal TurnTrace? Tracing { get; set; }
    internal IChatStreamer? Chat { get; set; }

    // Sentences GPT wrote that claimed or promised a booking and were replaced
    public List<string> Guarded { get; } = [];

    // The requests and lookups of the reply, in the order they finished (a lookup runs on another thread: the list is guarded)
    private readonly List<BrainStep> _steps = [];

    public void AddStep(BrainStep step)
    {
        lock (_steps)
            _steps.Add(step);
    }

    public IReadOnlyList<BrainStep> Steps
    {
        get
        {
            lock (_steps)
                return _steps.ToList();
        }
    }
}

// The brain of one call. It owns the conversation, what has been learned (CallMemory), the tools GPT may
// call (BrainTools) and the claim guard, and turns a caller's words into sentences for the voice:
//
//   caller turn -> prompt with the call state -> GPT streams text (and may call tools) -> each sentence is
//   screened by the guard -> spoken. If GPT called tools, they run in code, their results go back to GPT and it
//   continues (a second round), e.g. read_back -> it reads the summary aloud.
//
// The brain knows no business. Everything that makes it one kind of agent or another is in the FLOW it was
// given (persona, knowledge, fields, completion, hand-offs, rules). A hand-off swaps the flow mid-call: the new
// flow's prompt, tools, memory and guard take over, and the details named in "carry" come across.
//
// A tool that only records something (save_info, end_call) needs no second round when GPT already answered the
// caller in the same reply; one whose result GPT has to relay (read_back, submit, take_message, hand_off) always gets one.
//
// Used from two threads (the call's event loop adds turns and commits replies, a reply task runs
// RespondAsync), so every access to the conversation, the memory and the flow happens under one lock.
public sealed partial class ConversationBrain : IHandoffTarget
{
    private readonly object _gate = new();
    private readonly IChatStreamer _chat;
    private (string Call, int Turn, int Attempt)? _lastWritten;   // the latest trace written: what the caller later heard of it is added to it (TurnTrace.WriteDelivery)
    private TurnTrace? _turnTrace;   // the latest reply's trace (Agent:TraceFolder), until it is written
    private int _replies;
    private readonly ISubmissionStore _submissions;
    private readonly IDataAccess? _data;
    private readonly CallContext? _context;
    private string? _callerName;   // the recognised caller's name for the dashboard (the flow's persona.callerName), once the recognition has run
    private readonly Queue<string> _checkingLines = new();   // the lines still to be said before lookups (see CheckingLine)
    private string? _checkingText, _lastCheckingLine;
    private int _checkingRest;   // replies with a lookup that still go without a line (Agent:CheckingRest)
    private bool _checkingSaidInCall;   // "let me check that" has been said in this call (see Agent:CheckingOncePerCall)
    // Each flow of the call has its own conversation, lookups, details, tools and guard (FlowSession); the names below are those of the flow the call is in NOW
    private readonly CallIdentity _identity = new();
    private readonly Dictionary<string, FlowSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private FlowSession _active;
    private int _menuSwitches;   // the flow was changed from outside a reply (a menu key): a reply still running belongs to the flow that was left
    private LookupState _lookups => _active.Lookups;
    private List<ChatMessage> _history => _active.History;
    private Flow _flow => _active.Flow;
    private CallMemory _memory => _active.Memory;
    private BrainTools _tools => _active.Tools;
    private ClaimGuard _guard => _active.Guard;

    // Words from the call's own data that the speech recogniser should listen for (a flow query's "keyterms"): all of them, each time one is added
    public event Action<IReadOnlyList<string>> KeytermsLearned
    {
        add => _identity.KeytermsChanged += value;
        remove => _identity.KeytermsChanged -= value;
    }
    private readonly IFlowLookup _flows;
    private readonly AgentOptions _options;
    private readonly string _tag;
    private readonly string _callSid;
    private readonly ILogger _logger;
    private readonly IMeetingScheduler? _scheduler;   // the calendar of the call (null: no calendar: a time is only the caller's words)
    private int _handoffs;
    private Task _recognition = Task.CompletedTask;   // the lookups that recognise the caller by the call's number, started with the call

    // the mail service for reports a verified caller asks for. Null: no report is offered
    public Reports.ReportMail? ReportMail { get; init; }
    public Issues.IssueDesk? IssueDesk { get; init; }

    // data / context: the database the flow's lookups and database save run on, and what the call knows (the numbers). Optional.
    public ConversationBrain(IChatStreamer chat, ISubmissionStore submissions, IFlowLookup flows, AgentOptions options, Flow flow,
        string tag, string callSid, ILogger logger, IDataAccess? data = null, CallContext? context = null, IMeetingScheduler? scheduler = null)
    {
        _scheduler = scheduler;
        _data = data;
        _context = context;
        _chat = chat;
        _submissions = submissions;
        _flows = flows;
        _options = options;
        _tag = tag;
        _callSid = callSid;
        _logger = logger;
        _active = _sessions[flow.Agent] = new FlowSession(_identity);
        Assemble(_active, flow, carriedTurn: 0);
    }

    // The flow's own details, tools and guard in its session; the tools read only that session's words and lookups
    private void Assemble(FlowSession session, Flow flow, int carriedTurn)
    {
        var memory = new CallMemory(flow.Fields, flow.Completion.ConfirmBefore) { Turn = carriedTurn, ReadBackText = flow.Completion.ReadBack };
        FlowSave? messageSave = _options.MessageSave is { Table.Length: > 0 } m
            ? new FlowSave { Connection = m.Connection, Table = m.Table, Columns = m.Columns }
            : null;
        session.Flow = flow;
        session.Lookups.Scope = FlowIdentity.NamesUsedBy(flow, _options.MessageSave?.Columns.Values);
        session.Memory = memory;
        session.Tools = new BrainTools(flow, memory, _submissions, _callSid, this, session.CallerWords, session.LatestCallerWords, _data, _context, session.Lookups, _scheduler, messageSave);
        session.Guard = new ClaimGuard(flow.Limits);
    }

    private string LatestCallerWords() => _active.LatestCallerWords();

    // A reply that was started before a menu key moved the call to another flow: nothing more of it is asked, said or kept
    private bool LeftByMenu(int switchesAtStart) => Volatile.Read(ref _menuSwitches) != switchesAtStart;

    // The call is over: every flow's conversation, lookups, verification and details are dropped, with what the call knew about the caller
    public void DiscardFlows()
    {
        lock (_gate)
        {
            var flow = _flow;
            if (_turnTrace is { } unfinished)
            {
                _turnTrace = null;
                Finish(unfinished, "replaced", "");
            }
            foreach (var session in _sessions.Values)
            {
                session.History.Clear();
                session.Lookups.Clear();
            }
            _sessions.Clear();
            _identity.Clear();
            _frontDesk = null;
            _key1 = null;
            _key2 = null;
            _callBack = null;
            _feedback = null;
            _key4 = null;
            _callerName = null;
            _active = _sessions[flow.Agent] = new FlowSession(_identity);
            Assemble(_active, flow, carriedTurn: 0);
        }
    }

    // GPT asked to end the call: the session hangs up once the reply has been spoken
    public bool EndRequested { get { lock (_gate) return _tools.EndRequested || ActiveEngine?.Ended == true || UsesNewMenu && _frontDesk?.Ended == true; } }

    // What the current flow makes the agent say without asking GPT (each falls back to the Agent settings)
    public string Greeting { get { lock (_gate) return _flow.Persona.Greeting ?? _options.Greeting ?? Policy.Policy.Current.Text("greeting"); } }
    // What the call says first: the flow's greeting for a caller it RECOGNISED when it has one that fits what the recognition found, else the plain greeting.
    // personal tells which. Names are never logged: the caller only learns of it from the log line that says a known caller was greeted.
    public string OpeningGreeting(out bool personal)
    {
        lock (_gate)
        {
            var known = _lookups.Known;
            foreach (var candidate in _flow.Persona.GreetingKnown)
            {
                if (string.IsNullOrWhiteSpace(candidate) || !TextTemplate.Columns(candidate).All(c => known.TryGetValue(c, out var v) && !string.IsNullOrWhiteSpace(v)))
                    continue;
                personal = true;
                return TextTemplate.Render(candidate, known.ToDictionary(k => k.Key, k => (string?)k.Value, StringComparer.OrdinalIgnoreCase));
            }
            personal = false;
            return Greeting;
        }
    }

    public string Goodbye { get { lock (_gate) return _flow.Persona.Goodbye ?? _options.Goodbye ?? Policy.Policy.Current.Text("goodbye"); } }
    public string FallbackText { get { lock (_gate) return _flow.Persona.Fallback ?? _options.FallbackText ?? Policy.Policy.Current.Text("fallback"); } }

    public string FlowName { get { lock (_gate) return _flow.Agent; } }

    // The keypad menu of the flow the call is in now (null: none)
    public FlowMenu? Menu { get { lock (_gate) return _flow.Menu; } }

    // The last thing the caller said (as the brain has it, joined if they added words): for the log
    public string LastCallerText
    {
        get
        {
            lock (_gate)
                return KeypadText.Masked(_history.LastOrDefault(m => m.Role == "user")?.Content);   // keys typed on the keypad are never logged
        }
    }

    public BrainState State()
    {
        lock (_gate)
            return new BrainState(_flow.Agent, _memory.Known, _memory.MissingRequired, _memory.RequestSubmitted, _memory.RequestId, EndRequested,
                _identity.AnyKnown, _key1?.Verified == true || _key4?.Verified == true || _sessions.Values.Any(s => s.Lookups.Remembered.Count > 0), _lookups.TotalMisses, _callerName);
    }

    // ── the conversation ──────────────────────────────────────────────────────

    // Fields the flow fills from what the call knows (FlowField.Prefill): the number on file and the number that called. Under the brain's lock. A value that does not pass the
    // field's checks, or that is not known, is left for the caller to give. The log names the fields filled, never their values.
    private void ApplyPrefill()
    {
        var filled = new List<string>();
        var values = _lookups.Known.ToDictionary(k => k.Key, k => (string?)k.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var name in CallContext.Names)
            if (_context?.Value(name) is { Length: > 0 } fromCall)
                values[name] = fromCall;
        foreach (var field in _flow.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Prefill)))
        {
            // every value outside [ optional parts ] must be known ("{known_first_name}[ {known_last_name}]": a user without a last name is still filled with the first)
            var required = TextTemplate.RequiredColumns(field.Prefill!);
            if (_memory.Known.ContainsKey(field.Name) || !required.All(c => values.TryGetValue(c, out var v) && !string.IsNullOrWhiteSpace(v)))
                continue;
            if (_memory.Save(field.Name, TextTemplate.Render(field.Prefill!, values)).Ok)
                filled.Add(field.Name);
        }
        if (filled.Count > 0)
            _logger.LogInformation("BRAIN [{Tag}] filled from what the call knows: {Fields} (read back to the caller before the request is saved)", _tag, string.Join(", ", filled));
    }

    // Starts the flow's recognising queries (the caller's number against the database) while the greeting is being spoken. The first reply
    // waits for them (briefly), so that its prompt already knows whether the number is on file. Never throws: a failure leaves the caller unknown.
    public void StartRecognition(CancellationToken ct)
    {
        BrainTools tools;
        lock (_gate)
            tools = _tools;
        _recognition = Task.Run(async () =>
        {
            try
            {
                if (await tools.RecogniseAsync(ct) is { Length: > 0 } line)
                    _logger.LogInformation("BRAIN [{Tag}] caller recognition: {Line}", _tag, line);
                lock (_gate)
                    if (ReferenceEquals(_tools, tools))
                    {
                        ApplyPrefill();
                        _callerName = ResolveCallerName();
                    }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "BRAIN [{Tag}] caller recognition failed: the caller stays unknown", _tag);
            }
        }, CancellationToken.None);
    }

    // The first of the flow's persona.callerName that the recognition has every value for (under the brain's lock); null: none, or the caller is not recognised
    private string? ResolveCallerName()
    {
        var known = _lookups.Known;
        foreach (var candidate in _flow.Persona.CallerName)
        {
            if (string.IsNullOrWhiteSpace(candidate) || TextTemplate.RequiredColumns(candidate).Any(c => !known.TryGetValue(c, out var v) || string.IsNullOrWhiteSpace(v)))
                continue;
            var name = TextTemplate.Render(candidate, known.ToDictionary(k => k.Key, k => (string?)k.Value, StringComparer.OrdinalIgnoreCase)).Trim();
            if (name.Length > 0)
                return name;
        }
        return null;
    }

    // The recognition has ended (with the caller known or not)
    public bool RecognitionOver => _recognition.IsCompleted;

    // Waits for the recognition that was started with the call, at most `limit`; true when it is over (it never throws: a failure leaves the caller unknown)
    public async Task<bool> WaitForRecognitionAsync(TimeSpan limit, CancellationToken ct)
    {
        if (_recognition.IsCompleted)
            return true;
        try
        {
            await _recognition.WaitAsync(limit, ct);
            return true;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("BRAIN [{Tag}] caller recognition is still running after {Ms} ms: the call goes on without it", _tag, (int)limit.TotalMilliseconds);
            return false;
        }
    }

    // The agent said this without GPT (the greeting)
    public void AddAgentLine(string text)
    {
        lock (_gate)
            _history.Add(ChatMessage.Assistant(text));
    }

    public void ReplyCutOff()
    {
        lock (_gate)
        {
            _tools.ReadBackCutOff();
            ActiveEngine?.CutOff();
        }
    }

    public void AddCallerTurn(string text)
    {
        lock (_gate)
        {
            if (IsSaidSecret(text))
                text = KeypadText.SaidAloud;
            _memory.Turn++;
            _memory.NoteCallerWords(text);
            _history.Add(ChatMessage.User(text));
            Trim();
        }
    }

    // The caller kept talking before any reply was heard: their new words belong to the same turn
    public void AmendLastCallerTurn(string text)
    {
        lock (_gate)
            if (_history.Count > 0 && _history[^1].Role == "user")
            {
                var joined = $"{_history[^1].Content} {text}";
                _history[^1] = ChatMessage.User(IsSaidSecret(joined) ? KeypadText.SaidAloud : joined);
                _memory.NoteCallerWords(_history[^1].Content);   // the whole turn: "yes... actually wait" takes the yes back
            }
    }

    // The reply was spoken: it becomes part of the conversation
    // interruptedOf: the caller cut the reply off; this is what they heard of it and that is how long the reply was (the trace says so)
    public void CommitReply(string text, int? interruptedOf = null)
    {
        lock (_gate)
        {
            if (interruptedOf is not null)
                ActiveEngine?.CutOff(text);
            if (_turnTrace is { } trace)
            {
                _turnTrace = null;
                if (interruptedOf is { } whole)
                    trace.Delivery = $"interrupted: about {(text ?? "").Trim().Length} of {whole} characters heard";
                Finish(trace, "spoken", text ?? "");
            }
            if (!string.IsNullOrWhiteSpace(text))
                _history.Add(ChatMessage.Assistant(text));
            Trim();
        }
    }

    // The caller cut the agent off while its last line was still playing: the conversation keeps only what they heard of it (heard; empty: none
    // of it). Changed only when that line is the last message and is the whole line, so nothing else is ever touched.
    public void CutLastAgentLine(string whole, string heard)
    {
        lock (_gate)
        {
            // what the application believes the caller heard is cut back too, whatever the model's history holds
            if (heard.Trim() != whole.Trim())
            {
                ActiveEngine?.CutOff(heard);
                if (_lastWritten is { } written && !string.IsNullOrWhiteSpace(_options.TraceFolder))
                    TurnTrace.WriteDelivery(_options.TraceFolder, written.Call, written.Turn, written.Attempt, $"cut off after it was sent: about {heard.Trim().Length} of {whole.Trim().Length} characters heard");
            }
            if (_history.Count == 0 || _history[^1].Role != "assistant" || (_history[^1].Content ?? "").Trim() != whole.Trim() || heard.Trim() == whole.Trim())
                return;
            if (heard.Trim().Length == 0)
                _history.RemoveAt(_history.Count - 1);
            else
                _history[^1] = ChatMessage.Assistant(heard.Trim());
        }
    }

    // The first request the brain would make if the caller's turn ended with these words, without changing anything: the call
    // starts it early (see SpeculativeChat). It must equal the real request, byte for byte, or the early answer is not used.
    public (IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ToolDefinition> Tools, string? ForceTool) PreviewRequest(string callerText)
    {
        lock (_gate)
        {
            var history = new List<ChatMessage>(_history) { ChatMessage.User(callerText) };
            Trim(history);
            IReadOnlyList<ChatMessage> messages = [ChatMessage.System(PromptBuilder.Build(_flow, _memory, _tools.HasLookups, _lookups.Remembered, known: _lookups.Known, lookedUp: _lookups.ForPrompt(LookupState.PromptChars), today: _tools.TodayLine, held: _lookups.Held, notShown: _lookups.NotInPrompt(LookupState.PromptChars))), .. history];
            return (messages, _tools.ReplyDefinitions, ReplyArgs.FunctionName);
        }
    }

    private void Trim() => Trim(_history);

    // The conversation the model is given: the last Agent:MaxHistoryMessages messages. Under the brain's lock.
    private void Trim(List<ChatMessage> history)
    {
        var extra = history.Count - Math.Max(2, _options.MaxHistoryMessages);
        if (extra > 0)
            history.RemoveRange(0, extra);
    }

    // What the call holds now, for the turn trace: the flow's orchestrator state and context line, the value it holds (the quote in hand), the verification
    private object TraceState() => new
    {
        flow = _flow.Agent,
        held = _lookups.Held,
        verified = _lookups.Remembered.Count > 0,
    };

    // A trace for this turn, told what it must never write: the verifying lookups of every flow this call has been in, the shared passcode, and
    // whatever was typed on the keypad. Under the brain's lock.
    private TurnTrace NewTrace()
    {
        var trace = new TurnTrace
        {
            Call = _tag, Turn = _memory.Turn, Attempt = ++_replies, Flow = _flow.Agent,
            Heard = TurnTrace.Safe(_history.LastOrDefault(m => m.Role == "user")?.Content), StateBefore = TraceState(),
        };
        TellSecrets(trace);
        return trace;
    }

    private void TellSecrets(TurnTrace trace)
    {
        foreach (var query in _sessions.Values.Select(s => s.Flow).Append(_flow).SelectMany(f => f.Queries).Where(q => q.Remember.Count > 0))
            trace.Verifying(query.Name, query.Args.Select(a => a.Name));
        trace.Secret(_context?.SharedPasscode);
        foreach (var message in _sessions.Values.SelectMany(s => s.History).Where(m => m.Role == "user" && KeypadText.IsTyped(m.Content)))
            trace.Secret(message.Content);
    }

    // The reply's trace, told again of what it must not write: a hand-off in this reply may have brought a flow with its own verifying lookup
    private TurnTrace? TraceOf(BrainReply reply)
    {
        lock (_gate)
        {
            if (reply.Tracing is { } trace)
                TellSecrets(trace);
            return reply.Tracing;
        }
    }

    private void Finish(TurnTrace trace, string outcome, string spoke)
    {
        lock (_gate)
        {
            trace.Spoke = spoke;
            trace.Delivery ??= outcome == "spoken" ? "sent to the voice in full" : $"not spoken ({outcome})";
            _lastWritten = (trace.Call, trace.Turn, trace.Attempt);
            trace.StateAfter = TraceState();
            TellSecrets(trace);
            trace.Write(_options.TraceFolder, outcome);
        }
    }

    private List<ChatMessage> BuildMessages(IReadOnlyList<ChatMessage> thisReply)
    {
        lock (_gate)
            return [ChatMessage.System(PromptBuilder.Build(_flow, _memory, lookups: _tools.HasLookups, remembered: _lookups.Remembered, known: _lookups.Known, lookedUp: _lookups.ForPrompt(LookupState.PromptChars), today: _tools.TodayLine, held: _lookups.Held, notShown: _lookups.NotInPrompt(LookupState.PromptChars))), .. _history, .. thisReply];
    }

    // ── hand-off to another flow ─────────────────────────────────────────────

    // Called by the hand_off tool, which runs under the brain's lock
    public HandoffOutcome HandOff(string to)
    {
        lock (_gate)
        {
            if (_memory.RequestSubmitted)
                return Refused(Policy.Policy.Current.Text("handOffAlreadySaved"));
            var handoff = _flow.Handoffs.FirstOrDefault(h => h.To.Equals(to?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (handoff is null)
                return Refused(Policy.Policy.Current.Text("handOffNoSuchTarget", ("to", to), ("options", string.Join(", ", _flow.Handoffs.Select(h => h.To)))));
            if (_handoffs >= _options.MaxHandoffs)
                return Refused(Policy.Policy.Current.Text("handOffTooMany", ("count", _handoffs.ToString())));
            if (_flows.Get(handoff.To) is not { } target)
                return Refused(Policy.Policy.Current.Text("handOffUnavailable", ("to", handoff.To)));

            return Swap(target, handoff.Carry, handoff.Say, "hand_off");
        }
    }

    // A key of the flow's keypad menu chose another flow: the same swap as a hand-off (the recognised number is the call's; what each flow looked up
    // and verified stays in that flow), but not limited to the flow's hand-offs (the menu was checked when the flows loaded) and with nothing carried: it is the
    // caller's choice, not the model's. Called from the call's event loop.
    public HandoffOutcome SwitchFlow(string to)
    {
        lock (_gate)
        {
            if (_flows.Get(to) is not { } target)
                return Refused(Policy.Policy.Current.Text("handOffUnavailable", ("to", to)));
            if (_handoffs >= _options.MaxHandoffs)
                return Refused(Policy.Policy.Current.Text("handOffTooMany", ("count", _handoffs.ToString())));
            Interlocked.Increment(ref _menuSwitches);
            return Swap(target, [], null, "menu switch");
        }
    }

    // The flow's own question for its first missing detail (no "Thanks." before it), for after a switch with a fixed line. Null: it asks nothing.
    public string? OpeningQuestion()
    {
        lock (_gate)
        {
            var next = _memory.MissingRequired.FirstOrDefault();
            var hint = _flow.Fields.FirstOrDefault(f => f.Name == next)?.Hint;
            return string.IsNullOrWhiteSpace(hint) ? null : hint.Trim();
        }
    }

    // Under the brain's lock: the call goes on in another flow, in that flow's own session (a new one the first time, the same one when the call comes back).
    // Nothing of the flow that is left goes along, except the details named in "carry" and, for a hand-off the model made, the caller's words that asked for it.
    private HandoffOutcome Swap(Flow target, IEnumerable<string> carry, string? say, string how)
    {
        var from = _flow;
        var oldKnown = _memory.Known;
        var turn = _memory.Turn;
        var asked = how == "hand_off" && _history.LastOrDefault(m => m.Role == "user") is { } words && !KeypadText.IsTyped(words.Content) ? words : null;
        var returning = _sessions.TryGetValue(target.Agent, out var session);
        if (!returning)
            session = _sessions[target.Agent] = new FlowSession(_identity);
        if (!returning || !ReferenceEquals(session!.Flow, target))   // the flow file was saved again since: its new rules, with its own conversation and lookups
            Assemble(session!, target, turn);
        var memory = session!.Memory;
        memory.Turn = turn;
        var carried = memory.CarryFrom(oldKnown, carry);

        _active = session;
        if (asked is not null)
        {
            _history.Add(asked);
            Trim();
        }
        _handoffs++;
        ApplyPrefill();   // the number on file already told this flow who is calling

        var result = BrainTools.Json(new
        {
            switched = true,
            now_handling = target.Agent,
            about = target.Description,
            carried,
            known = memory.Known,
            still_needed = memory.MissingRequired,
            say = string.IsNullOrWhiteSpace(say) ? null : FlowText.Fill(say, memory.Known),
            instruction = Policy.Policy.Current.Text("handOffInstruction"),
        });
        return new HandoffOutcome(true, result,
            $"{how} {from.Agent} -> {target.Agent}, carried: {(carried.Count == 0 ? "nothing" : string.Join(",", carried.Keys))}");
    }

    private static HandoffOutcome Refused(string reason) =>
        new(false, BrainTools.Json(new { switched = false, error = reason }), $"hand_off refused: {reason}");

    // ── a reply ───────────────────────────────────────────────────────────────

    private sealed class ReplyScreen
    {
        public string? LastSubstitute;
    }

    // A request to the model, for the call's history: when it began, how long to its first words, how long in all, what it cost; (failed) when the stream did not finish
    // model: the one that answered (the response names it), else the one the request went to
    private void AddRequestStep(BrainReply reply, int round, long requestTs, long firstTextMs, ChatUsage? usage, bool streamed) =>
        reply.AddStep(new BrainStep("llm_request", requestTs, (long)Stopwatch.GetElapsedTime(requestTs).TotalMilliseconds, $"round {round + 1}{(streamed ? "" : " (did not finish)")}",
            firstTextMs < 0 ? null : firstTextMs, usage?.Prompt, usage?.Cached, usage?.Completion, Model: usage?.Model ?? _chat.Model));

    // The sentences of the reply, screened, as they are produced. Agent:ReplyMode decides how GPT is asked: "structured" (one
    // request per turn, ConversationBrain.Structured.cs) or "tools" (text and separate functions, below).
    public async IAsyncEnumerable<string> RespondAsync(BrainReply reply, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(_options.TraceFolder))
            lock (_gate)
            {
                if (_turnTrace is { } unfinished)
                    Finish(unfinished, "replaced", "");
                _turnTrace = reply.Tracing = NewTrace();
                reply.Chat = new TracingChat(_chat, () => TraceOf(reply));
            }
        var completed = false;
        var said = new StringBuilder();
        try
        {
            await foreach (var sentence in AnswerAsync(reply, ct).WithCancellation(ct))
            {
                said.Append(sentence).Append(' ');
                yield return sentence;
            }
            completed = true;
        }
        finally
        {
            // a reply that was stopped or failed is never committed: its trace is written now. A completed one waits to be heard (CommitReply)
            if (!completed && reply.Tracing is { } trace)
                Finish(trace, ct.IsCancellationRequested ? "cancelled" : "failed", said.ToString().Trim());
        }
    }

    private async IAsyncEnumerable<string> AnswerAsync(BrainReply reply, [EnumeratorCancellation] CancellationToken ct)
    {
        await WaitForRecognitionAsync(TimeSpan.FromMilliseconds(_options.ReplyRecognitionWaitMs), ct);
        if (SaveTypedNumber() is { } typedNumber)
            reply.Tools.Add(new ToolTrace("save_info", "{}", "{}", typedNumber));   // the digits stay out of the trace (the log line masks them)
        if (SaidInsteadLine() is { } instead)
        {
            var spoken = new StringBuilder();
            var screen = new ReplyScreen();
            var state = new SpeechState();
            foreach (var sentence in SentencesOf(instead))
                if (Speak(sentence, reply, screen, state, spoken) is { } safe)
                    yield return safe;
            reply.Text = spoken.ToString().Trim();
            yield break;
        }
        if (UsesNewEngine)
        {
            await foreach (var sentence in UsesNewMenu ? MenuAnswerAsync(reply, ct) : EngineAnswerAsync(reply, ct))
                yield return sentence;
            yield break;
        }
        await foreach (var sentence in RespondStructuredAsync(reply, ct).WithCancellation(ct))
            yield return sentence;
    }

    // Returns what may be spoken for this sentence, or null to say nothing (a substitute already said in this reply)
    private string? Screen(string sentence, BrainReply reply, ReplyScreen screen)
    {
        GuardVerdict verdict;
        lock (_gate)
            verdict = _guard.Check(sentence, _memory.RequestSubmitted);
        if (!verdict.Replaced)
            return sentence;

        reply.Guarded.Add(sentence);
        _logger.LogWarning("GUARD [{Tag}] replaced a sentence the policy forbids: \"{Sentence}\" (matched \"{Match}\") with \"{Substitute}\"",
            _tag, sentence, verdict.Matched, verdict.Text);
        if (verdict.Text == screen.LastSubstitute)
            return null;
        screen.LastSubstitute = verdict.Text;
        return verdict.Text;
    }
}
