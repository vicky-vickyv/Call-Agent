using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using IVRAgent.Voice.Engine;
using IVRAgent.Voice.Engine.Key1;
using IVRAgent.Voice.Engine.Key2;
using IVRAgent.Voice.Engine.Key3;
using IVRAgent.Voice.Engine.Key4;
using IVRAgent.Voice.Engine.Key5;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Voice.Brain;

// The new engine on a phone call: always for keys 1 and 4, and for keys 2 and 3 when Agent:NewKey2, NewKey3 are on. While the call is in one of those flows, its replies come from Engine/ and not from
// the flow file's prompt. Everything around the reply (voice, keypad, barge-in, recording, transcript, hang-up) is the call's, as before.
public sealed partial class ConversationBrain
{
    private const string MenuFlowName = "front_desk";
    private const string Key1FlowName = "tracking_desk";
    private const string Key2FlowName = "demo_request";
    private const string CallBackFlowName = "callback_request";     // key 3: nobody could be reached
    private const string FeedbackFlowName = "satisfaction_check";   // key 3: back after talking to the team
    private const string Key4FlowName = "quotes_desk";
    private const string Key5FlowName = "app_support";

    private FrontDesk? _frontDesk;                          // the main menu, until it has sent the caller on
    private Key1Flow? _key1;                                // one of each for the call, made when the caller first speaks or types there
    private Key2Flow? _key2;
    private Key2Flow? _callBack;
    private FeedbackFlow? _feedback;
    private Key4Flow? _key4;
    private Key5Flow? _key5;
    private readonly SemaphoreSlim _engineTurn = new(1, 1); // one reply at a time: a reply that was cut off finishes before the next starts

    // The call is in a flow the new engine answers
    public bool UsesNewEngine => UsesNewMenu || UsesNewKey1 || UsesNewKey2 || UsesNewCallBack || UsesNewFeedback || UsesNewKey4 || UsesNewKey5;

    private bool UsesNewMenu => InFlow(_options.NewMenu, MenuFlowName);
    private bool UsesNewKey1 => _data is not null && InFlow(true, Key1FlowName);
    private bool UsesNewKey2 => InFlow(_options.NewKey2, Key2FlowName);
    private bool UsesNewCallBack => InFlow(_options.NewKey3, CallBackFlowName);
    private bool UsesNewFeedback => InFlow(_options.NewKey3, FeedbackFlowName);
    private bool UsesNewKey4 => _data is not null && InFlow(true, Key4FlowName);
    private bool UsesNewKey5 => InFlow(true, Key5FlowName);

    private bool InFlow(bool on, string name)
    {
        lock (_gate)
            return on && _flow.Agent.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    // the flow with a passcode that is in use now has had it (or takes no more, or has ended the call): no more keys are asked for
    private bool EnginePasscodeDone => UsesNewKey1 ? _key1 is { Verified: true } or { Locked: true } or { Ended: true }
        : UsesNewKey5 ? _key5 is { Verified: true } or { Locked: true } or { Ended: true }
        : UsesNewKey4 && _key4 is { Verified: true } or { Locked: true } or { Ended: true };
    private ICallFlow? ActiveEngine => UsesNewKey1 ? _key1 : UsesNewKey2 ? _key2 : UsesNewCallBack ? _callBack : UsesNewFeedback ? _feedback : UsesNewKey4 ? _key4 : UsesNewKey5 ? _key5 : null;

    // The main menu by speech (a key press never comes here: the call switches the flow itself). It only sends the caller on, or takes a message.
    private async IAsyncEnumerable<string> MenuAnswerAsync(BrainReply reply, [EnumeratorCancellation] CancellationToken ct)
    {
        await _engineTurn.WaitAsync(ct);
        string line;
        Desk? chosen;
        try
        {
            _engineReply = reply;
            FrontDesk desk;
            string words;
            lock (_gate)
            {
                desk = _frontDesk ??= new FrontDesk(new RecordedChat(this), new EngineStore(this), _callSid);
                words = _history.LastOrDefault(m => m.Role == "user")?.Content ?? "";
            }
            var saved = desk.Saved;
            line = await desk.HandleAsync(words, ct);
            chosen = desk.Chosen;
            if (desk.Saved > saved)
                reply.Tools.Add(new ToolTrace("take_message", "{}", "{}", "saved"));
            if (chosen is not null)
                lock (_gate)
                    _frontDesk = null;   // back at the menu later, it starts afresh
        }
        finally
        {
            _engineReply = null;
            _engineTurn.Release();
        }

        // speech cannot start a transfer: only the key does
        if (chosen == Desk.Marketing)
            line = "To speak to our marketing team, please press 3 on your keypad.";
        else if (chosen is { } to)
        {
            FlowMenuOption? option;
            lock (_gate)
                option = _flow.Menu?.Options.FirstOrDefault(o => o.Key == ((int)to).ToString());
            var moved = option?.Flow is { } flow ? HandOff(flow) : null;
            if (moved is not { Ok: true })
                line = FallbackText;
            else
            {
                reply.Tools.Add(new ToolTrace("hand_off", "{}", "{}", moved.LogLine));
                // a demo: the caller's own words go with them, so a name or a time they said is not asked for again
                if (UsesNewKey2)
                {
                    reply.OnFirstText?.Invoke();
                    reply.OnFirstSentence?.Invoke();
                    yield return line;
                    await foreach (var sentence in EngineAnswerAsync(reply, ct, arriving: true))
                        yield return sentence;
                    reply.Text = $"{line} {reply.Text}".Trim();
                    yield break;
                }
                // the same line as the key says
                line = $"{MenuLine(option!)} {OpeningQuestion()}".Trim();
            }
        }
        reply.OnFirstText?.Invoke();
        reply.OnFirstSentence?.Invoke();
        reply.Text = line;
        yield return line;
    }

    // arriving: these are the words that brought the caller here from another flow
    private async IAsyncEnumerable<string> EngineAnswerAsync(BrainReply reply, [EnumeratorCancellation] CancellationToken ct, bool arriving = false)
    {
        await _engineTurn.WaitAsync(ct);
        _engineReply = reply;
        Task? work = null;
        try
        {
            ICallFlow flow = ActiveEngine ?? (UsesNewKey1 ? await StartKey1Async(ct)
                : UsesNewKey2 ? _key2 = StartRequest(callBack: false)
                : UsesNewCallBack ? _callBack = StartRequest(callBack: true)
                : UsesNewKey4 ? StartKey4()
                : UsesNewKey5 ? StartKey5()
                : StartFeedback());
            string words;
            lock (_gate)
                words = _history.LastOrDefault(m => m.Role == "user")?.Content ?? "";
            var typed = words.LastIndexOf(KeypadText.Marker, StringComparison.Ordinal);
            if (typed >= 0)
                words = words[(typed + KeypadText.Marker.Length)..].Trim();   // the engine takes the keys themselves

            if (arriving)
                (flow as Key2Flow)?.Arriving();
            var saved = flow.Saved;
            var lines = Channel.CreateUnbounded<string>();
            Task Write(string line)
            {
                lines.Writer.TryWrite(line);
                return Task.CompletedTask;
            }
            flow.SayNow = Write;    // "one moment"
            flow.SayPart = Write;   // the reply, as it is written
            work = Task.Run(async () =>
            {
                try { await flow.HandleAsync(words, ct); }
                finally { lines.Writer.TryComplete(); }
            }, CancellationToken.None);

            var said = new StringBuilder();
            await foreach (var line in lines.Reader.ReadAllAsync(ct))
            {
                if (said.Length == 0)
                {
                    reply.OnFirstText?.Invoke();
                    reply.OnFirstSentence?.Invoke();
                }
                // something was saved, which cannot be undone: the session then never drops this reply in favour of the caller's next words
                if (flow.Saved > saved)
                {
                    var what = (flow as Key2Flow)?.Booked == true ? "submit_request" : "take_message";
                    lock (reply.Tools)
                        if (!reply.Tools.Any(t => t.Name == what))
                            reply.Tools.Add(new ToolTrace(what, "{}", "{}", "saved"));
                }
                said.Append(said.Length > 0 ? " " : "").Append(line);
                yield return line;
            }
            await work;
            reply.Text = said.ToString();

            // the ears listen for the names in the caller's own data (projects, kinds of equipment, vendors), once the flow has them
            if (flow.Keyterms.ToList() is { Count: > 0 } names)
                lock (_gate)
                    _lookups.AddKeyterms(names);
        }
        finally
        {
            if (work is not null)
                try { await work; }
                catch (OperationCanceledException) { /* the reply was cut off */ }
                catch (Exception ex) { _logger.LogWarning(ex, "ENGINE [{Tag}] a reply failed", _tag); }
            _engineReply = null;
            _engineTurn.Release();
        }
    }

    // Who is calling is what the call already found out from the number: the engine is given that user, so there is one rule for who is known
    private async Task<Key1Flow> StartKey1Async(CancellationToken ct)
    {
        var flow = new Key1Flow(new RecordedData(this, _data!), new RecordedChat(this), _options.Passcode, _tag)
        {
            Messages = new EngineStore(this),
            Reports = ReportTalkFor(Key1FlowName),
            Reporting = IssueTalkFor(Key1FlowName),
            Trail = line => _logger.LogDebug("ENGINE [{Tag}] {Line}", _tag, line),
        };
        string? userId;
        lock (_gate)
            userId = Recognised("known_user_id");
        await flow.StartForUserAsync(userId, ct);
        lock (_gate)
            _key1 = flow;
        return flow;
    }

    // reports by email (none when the call was made without the mail service)
    private Reports.ReportTalk? ReportTalkFor(string flow) =>
        ReportMail?.Catalog.OfFlow(flow) is { } realm ? new Reports.ReportTalk(ReportMail, realm.Name, _callSid, _tag) : null;

    // a new issue on a project (none when the call was made without that service)
    private Issues.IssueTalk? IssueTalkFor(string flow) =>
        IssueDesk?.Catalog.OfFlow(flow) is { } realm ? new Issues.IssueTalk(IssueDesk, realm.Name, _callSid, _options.Passcode, _tag) : null;

    // the quote lookups are the flow file's own queries
    private Key4Flow StartKey4()
    {
        lock (_gate)
        {
            var flow = new Key4Flow(new RecordedData(this, _data!), new RecordedChat(this), _flow.Queries, _options.Passcode, _tag)
            {
                Messages = new EngineStore(this),
                Reports = ReportTalkFor(Key4FlowName),
                Trail = line => _logger.LogDebug("ENGINE [{Tag}] {Line}", _tag, line),
            };
            flow.StartForUser(Recognised("known_sales_user_id"), Recognised("known_sales_first_name"));
            return _key4 = flow;
        }
    }

    // app support: each app the number is known in, with the talk that mails its support team
    private Key5Flow StartKey5()
    {
        lock (_gate)
        {
            var apps = new List<SupportApp>();
            foreach (var realm in IssueDesk?.Catalog.Realms ?? [])
                if (IssueDesk!.CanMail(realm.Name) && Recognised(realm.KnownBy) is { Length: > 0 } user)
                    apps.Add(new SupportApp(realm.App, realm.Said, user, new Issues.IssueTalk(IssueDesk, realm.Name, _callSid, _options.Passcode, _tag, app: true)));
            var flow = new Key5Flow(apps, _options.Passcode, _tag)
            {
                Messages = new EngineStore(this),
                Keyterms = IssueDesk?.Catalog.Keyterms ?? [],
                Trail = line => _logger.LogDebug("ENGINE [{Tag}] {Line}", _tag, line),
            };
            flow.Start();
            return _key5 = flow;
        }
    }

    // a demo (key 2), or a call back when nobody could be reached (key 3)
    private Key2Flow StartRequest(bool callBack)
    {
        lock (_gate)
        {
            // what the flow already holds: the name on file, the number that called, anything said while being handed over
            var caller = new DemoCaller(_callSid, _memory.Known.GetValueOrDefault("name"), _memory.Known.GetValueOrDefault("phone"), Recognised("known_user_id"),
                _memory.Known.GetValueOrDefault("company"));
            var flow = new Key2Flow(new RecordedChat(this), callBack ? null : _scheduler, new EngineStore(this), _data is null ? null : new RecordedData(this, _data), caller, _tag)
            {
                CallBack = callBack,
                SaveTo = _flow.Completion.Save is { } save ? (save.Connection, save.Table) : null,
                Trail = line => _logger.LogDebug("ENGINE [{Tag}] {Line}", _tag, line),
            };
            flow.Start();   // the call has already said this line
            return flow;
        }
    }

    private FeedbackFlow StartFeedback() => _feedback = new FeedbackFlow(new RecordedChat(this), new EngineStore(this), _callSid, _tag)
    {
        Trail = line => _logger.LogDebug("ENGINE [{Tag}] {Line}", _tag, line),
    };

    // the request the engine would make for these words, to be started early (see SpeculativeChat)
    public EngineRequest? PreviewEngine(string words) => ActiveEngine?.Preview(words.Trim());

    private string? Recognised(string name) => _identity.Values(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }).GetValueOrDefault(name);

    // What the engine saves goes the same way as on every other flow, and the call's record shows it
    private sealed class EngineStore(ConversationBrain brain) : ISubmissionStore
    {
        public string Save(string kind, string flow, string callSid, IReadOnlyDictionary<string, string> fields, string? message)
        {
            lock (brain._gate)
            {
                if (kind == "message")
                {
                    var outcome = brain._tools.TakeMessageText(message ?? "", askedFor: flow == "front_desk");
                    return outcome.Ok ? "" : throw new InvalidOperationException(outcome.Error);
                }
                var id = brain._submissions.Save(kind, brain._flow.Agent, brain._callSid, fields, message);
                foreach (var (field, value) in fields)
                    brain._memory.Save(field, value);
                brain._memory.MarkSubmitted(id);
                return id;
            }
        }

        public IReadOnlyList<SubmissionRecord> List(int limit = 50, string? kind = null) => throw new NotSupportedException();
        public SubmissionRecord? Get(string id) => throw new NotSupportedException();
        public SubmissionDeleteResult DeleteForCall(string callSid) => throw new NotSupportedException();
    }
}
