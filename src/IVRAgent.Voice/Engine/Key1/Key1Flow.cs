using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Llm;
using IVRAgent.Voice.Engine;
using IVRAgent.Voice.Issues;
using IVRAgent.Voice.Reports;

namespace IVRAgent.Voice.Engine.Key1;

using Row = IReadOnlyDictionary<string, string?>;

// Key 1, project details, in one place: passcode, which project the caller is talking about, which read to make, what to say.
// Every figure comes from a row read here. The model says what was asked (Key1Understanding) and words the reply (Key1Wording).
public sealed class Key1Flow(IDataAccess db, IChatStreamer model, string passcode, string tag) : ICallFlow
{
    private const int MaxTries = 3;
    private const string Trouble = "Sorry, I'm having trouble getting your project data. Please ask me again in a moment.";
    private static readonly string[] Waits = ["Okay, one moment.", "Let me check that.", "One second.", "Let me look."];
    private readonly Key1Data _data = new(db, tag);
    private Caller? _caller;
    private IReadOnlyList<Project> _projects = [];
    private string _names = "";                    // the caller's projects and categories, given to the model
    private readonly Key1State _s = new();   // what the call remembers
    private readonly List<ChatMessage> _talk = []; // the small talk so far, so the model does not repeat itself

    public bool Ended { get; private set; }

    // speaks a short line while the answer is still being got, so the caller is not left in silence
    public Func<string, Task>? SayNow { get; set; }
    // when set, the whole reply is spoken through this, a sentence at a time while it is still being written; what HandleAsync
    // returns has then already been spoken
    public Func<string, Task>? SayPart { get; set; }
    // where a message for the team is saved; without it no message is offered or taken
    public ISubmissionStore? Messages { get; set; }
    // emailing a fixed report to a verified caller; without it (or without mail set up) nothing is offered
    public ReportTalk? Reports { get; set; }
    // creating a new issue on a project, for a verified caller; without it (or not set up) nothing is offered
    public IssueTalk? Reporting { get; set; }
    public Func<DateTime> Today { get; set; } = () => DateTime.Today;
    // one JSON line for each turn: what was heard, understood, read and said
    public Action<string>? Trail { get; set; }
    public TimeSpan RetryAfter { set => _data.RetryAfter = value; }

    private Func<CancellationToken, Task<Caller?>>? _lookup; // kept only while the caller lookup has not worked yet
    public bool Verified => _s.Verified;
    public bool Locked => _s.Locked;         // three wrong passcodes: only a message can be left now
    public int Saved { get; private set; }   // messages saved
    private IReadOnlyList<string> _kinds = [];     // the kinds of equipment and assets on the caller's projects
    // the names the speech recognition should listen for
    public IEnumerable<string> Keyterms => _projects.SelectMany(p => new[] { p.Name, p.Stored }).Distinct().Concat(_kinds);
    public EngineRequest? Preview(string words) =>
        Ended || !_s.Verified || _s.TakingMessage || words.Length == 0 || words.TrimEnd('#').All(char.IsAsciiDigit) || Reports?.Takes(words) == true || Reporting?.Takes(words) == true
            ? null : Key1Understanding.Request(_names, words, _s.AskedBefore, _s.Said);
    private bool _waited;          // the wait line has been said this turn
    private readonly List<string> _spoken = []; // what of this turn's reply has been spoken already
    private int _waits;
    private Ask? _understood;      // what the model reported this turn
    private int _failures;         // turns running in which the database or the model failed
    private bool _failed;
    private string? _error;

    // On a phone call the number has already been checked: userId is who it belongs to, null if nobody. The call has spoken the key's own
    // line, which asks a known caller for the passcode and invites anyone else to say their message, so nothing is returned to say.
    public async Task StartForUserAsync(string? userId, CancellationToken ct = default)
    {
        _lookup = userId is { Length: > 0 } id ? t => _data.UserAsync(id, t) : _ => Task.FromResult<Caller?>(null);
        try
        {
            await Recognise(ct);
        }
        catch (LookupFailedException)
        {
            return;   // tried again when they type the passcode
        }
        _s.TakingMessage = _caller is null && Messages is not null;
    }

    public async Task<string> StartAsync(string callerNumber, CancellationToken ct = default)
    {
        _lookup = t => _data.RecogniseAsync(callerNumber, t);
        try
        {
            await Recognise(ct);
        }
        catch (LookupFailedException)
        {
            // tried again when they type the passcode
            return _s.Said = "Please type your passcode on the keypad, then press the pound key.";
        }
        if (_caller is not null)
            return _s.Said = "Please type your passcode on the keypad, then press the pound key.";
        _s.OfferedMessage = Messages is not null;
        return _s.Said = "Project details are only given to a registered phone number." + (Messages is null ? "" : " Would you like to leave a message for the team?");
    }

    private async Task Recognise(CancellationToken ct)
    {
        _caller = await _lookup!(ct);
        _lookup = null;
    }

    public async Task<string> HandleAsync(string words, CancellationToken ct = default)
    {
        words = words.Trim();
        var timer = Stopwatch.StartNew();
        var heard = Safe(words);
        _waited = false;
        _spoken.Clear();
        _understood = null;
        _error = null;
        _failed = false;
        _data.Reads.Clear();
        string said;
        try
        {
            if (_lookup is not null)
                await Recognise(ct);
            said = await Reply(words, ct);
        }
        catch (LookupFailedException ex)
        {
            _error = ex.Message;
            said = Failed(Trouble);
        }
        if (!_failed)
            _failures = 0;
        said += Reporting?.TakeReminder();
        if (SayPart is not null)
        {
            var already = string.Join(" ", _spoken);
            var rest = said.StartsWith(already, StringComparison.Ordinal) ? said[already.Length..].Trim() : said;
            if (rest.Length > 0)
                await SayPart(rest);
        }
        Trail?.Invoke(JsonSerializer.Serialize(new
        {
            at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), call = tag, verified = _s.Verified, heard,
            understood = _understood, project = _s.Project?.Name, reads = _data.Reads, said, ms = timer.ElapsedMilliseconds, error = _error,
        }));
        return _s.Said = said;
    }

    // what to say when something failed: the second time running, a message is offered
    private string Failed(string first)
    {
        _failed = true;
        if (++_failures < 2 || Messages is null)
            return first;
        _s.OfferedMessage = true;
        return KeepsFailing.Offer;
    }

    // what may be written down: never a key press or a passcode
    private string Safe(string words) =>
        words.TrimEnd('#') is { Length: > 0 } keys && keys.All(char.IsAsciiDigit) ? "[keypad]"
        : !_s.Verified && Regex.IsMatch(words, SpokenDigits, RegexOptions.IgnoreCase) ? "[digits withheld]"
        : passcode.Length > 0 ? words.Replace(passcode, "[passcode]") : words;

    private const string SpokenDigits = @"(\d\W*){4}|\b((zero|oh|one|two|three|four|five|six|seven|eight|nine)\b\W*){4}";

    private async Task Wait()
    {
        if (_waited || SayNow is null)
            return;
        _waited = true;
        await SayNow(Waits[_waits++ % Waits.Length]);
    }

    // a new issue, when these words belong to one
    private async Task<string?> Reported(string words, CancellationToken ct)
    {
        static Choice Of(Project p) => new(p.Id, p.Name, p.Stored);
        if (Reporting is null || await Reporting.HandleAsync(words, _caller!.UserId, _projects.Select(Of).ToList(), _s.Project is { } on ? Of(on) : null, ct) is not { } reported)
            return null;
        _s.NewTurn();   // a yes or no after this is about the report, not about an earlier offer
        return reported;
    }

    private async Task<string> Reply(string words, CancellationToken ct)
    {
        // while an issue is being taken its questions come first: what is said then is not a message for the team
        if (Reporting?.Active == true && await Reported(words, ct) is { } going)
            return going;
        // a message can be left at any point, by anyone who calls
        if (Messages is not null && Message(words) is { } handled)
            return handled;
        if (!_s.Verified && Regex.IsMatch(words, @"\b(bye|goodbye|hang up)\b", RegexOptions.IgnoreCase))
        {
            Ended = true;
            return "Thanks for calling. Goodbye.";
        }
        if (_caller is null)
            return await Talk("This phone number is not registered, so you cannot give any project details on this call, with or without a passcode. " +
                "They need to call from their registered phone, or ask their administrator to register this one." +
                (Messages is null ? "" : " They can leave a message for the team."),
                words, "Project details are only given to a registered phone number.", ct);
        if (!_s.Verified && Regex.IsMatch(words, RepeatThat, RegexOptions.IgnoreCase))
            return "Please type your passcode on the keypad, then press the pound key.";
        if (!_s.Verified)
            return await Verify(words, ct);

        if (await Reported(words, ct) is { } begun)
            return begun;

        if (Reports is not null && await Reports.HandleAsync(words, _caller.UserId, ct) is { } mailed)
        {
            _s.NewTurn();   // a yes or no after this is about the report, not about an earlier offer
            return mailed;
        }

        // what the state alone can answer needs no model
        if (await FromState(words, ct) is { } known)
            return known;

        // a question will need a lookup: say so at once, not after the model has answered
        if (Regex.IsMatch(words, @"\b(how|what|which|when|list|show|tell|give|any|is there|are there)\b", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(words, @"\bhow are you\b|\bbye\b", RegexOptions.IgnoreCase))
            await Wait();
        Ask read;
        try
        {
            read = await Key1Understanding.ReadAsync(model, _names, words, _s.AskedBefore, _s.Said, tag, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _error = ex.Message;
            // the model could not be reached: say so, and keep the state so the same question works when asked again
            return Failed("Sorry, I didn't catch that. Could you say it again?");
        }
        read = Dated(read, words);
        _understood = read;
        _s.AskedBefore = words;
        _s.NewTurn();
        var ask = Narrowed(_s.CarryOver(read, words), words);
        // "tell me about the revert back": no project was made out, but the words sound like one
        if (ask.Project.Length == 0 && ask.Item.Length == 0 && ask.Type.Length == 0 && ask.About is "none" or "projects" && ask.Want is "overview" or "other"
            && SoundsLike(words) is { } maybe)
        {
            _s.Suggested = maybe;
            return $"Did you mean {maybe.Name}?";
        }
        // "the newest equipment", "the latest ones added": a list in date order, not a comparison of projects
        if (ask.About is "equipment" or "none" && _s.About == "equipment" | ask.About == "equipment"
            && Regex.IsMatch(words, @"\b(newest|latest|most recent(ly)?|recently added|last added)\b", RegexOptions.IgnoreCase))
            ask = ask with { Newest = true, Want = "list", About = "equipment", Unsupported = "" };
        // "what's the status of Riverbend?": the project's own status
        if (Regex.IsMatch(words, @"\bstatus\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(words, @"\b(issues?|tests?|equipment|assets?|pieces?)\b", RegexOptions.IgnoreCase)
            && ask.Want is not ("change" or "bye" or "message"))
            return ProjectStatus(ask, words);
        // nothing records where in a building anything is, and the model takes "hall after hall?" for small talk
        const string place = "(location|building|hall|room|floor|area)";
        // "at Beacon Point" is the project, but the model sometimes reports it as a location too. Dropped only if no place word was said.
        if (ask.Project.Length > 0 && Regex.IsMatch(ask.Unsupported, @"^((by|at) )?location$", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(words, $@"\b({place}s?|where)\b", RegexOptions.IgnoreCase))
            ask = ask with { Unsupported = "" };
        if (Regex.Match(words, $@"\b{place}([ -]?wise\b| (by|after) \1\b)|\b(by|per|each|every) {place}\b", RegexOptions.IgnoreCase) is { Success: true } where)
            ask = ask with { Want = "count", Unsupported = where.Value.ToLowerInvariant() };
        switch (ask.Want)
        {
            case "bye": Ended = true; return "Thanks for calling. Goodbye.";
            case "change" when Regex.IsMatch(words, ChangeWords, RegexOptions.IgnoreCase): return "I can only read your project details. I can't change anything.";
            // "just take it once at Beacon Point" asks to change nothing: it is the last question, about that project
            case "change":
                return ask.Project.Length > 0 && _s.Question is { } last ? await Answer(words, last with { Project = ask.Project }, ct)
                    : "Sorry, I didn't catch that. Could you say it again?";
            case "price" when Messages is not null:
                _s.OfferedMessage = true;
                return OffTopic.NoPrices;
            case "price": return "I don't have any prices.";
            case "message" when Messages is not null: return GoAhead();
            case "ranking": return Progress();
        }

        // "how many assets just with us?": words that narrow nothing
        if (ask.Unsupported.Length > 0 && ask.Unsupported.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => NoFilter.Contains(w.Trim('.', ',', '?'))))
            ask = ask with { Unsupported = "" };

        // never answer a narrower question with a wider figure: say what can't be done, and offer the total
        if (ask.Unsupported.Length > 0)
            return CantDo($"I can't filter or break it down by {ask.Unsupported.TrimEnd('.', '?')}.", ask);

        return await Answer(words, ask, ct);
    }

    // which issues, and which tests, are read from the words here: the model is not asked for them
    private Ask Narrowed(Ask ask, string words)
    {
        bool Is(string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

        var assets = Is(@"\basset tests?\b|\btests? (on|for|of) (the |my )?assets\b");
        var equipment = Is(@"\bequipment tests?\b|\btests? (on|for|of) (the |my )?equipment\b");
        if (assets != equipment && !Is(@"\b(equipment|assets?)( tests?)? (and|or|vs|versus|against) (the )?(equipment|asset)"))
            ask = ask with { About = "tests", Kind = assets ? "asset" : "equipment", Type = "", Item = "", By = ask.By == "kind" ? "" : ask.By, Unsupported = "" };

        if (ask.About == "issues" || ask.About == "none" && _s.About == "issues")
        {
            if (ask.State.Length == 0 && Is(@"\b(open|outstanding|unresolved)\b"))
                ask = ask with { State = "open" };
            // each issue's category and resolve-by date are told with it; only "by category" cannot be done
            if (Regex.IsMatch(ask.Unsupported, "categor|due|resolve|deadline", RegexOptions.IgnoreCase) && !Is(@"\b(by|per|each|every) category\b|\boverdue\b"))
                ask = ask with { Unsupported = "" };
        }
        return ask;
    }

    private const string ChangeWords =
        @"\b(change|update|edit|delete|remove|add|create|cancel|book|schedule|set|mark|sign|close|assign|rename|move|fix|make|put|reset|approve|send|raise|open)\b";
    private static readonly HashSet<string> NoFilter = new(StringComparer.OrdinalIgnoreCase)
        { "just", "with", "us", "me", "for", "there", "here", "this", "that", "these", "are", "is", "the", "now", "please", "we", "have", "our", "my", "of", "to" };

    // "last week" and "in 2025" are worked out here from the words. A greeting with "today" in it asks for nothing.
    private Ask Dated(Ask ask, string words)
    {
        if (Period.Read(words, Today()) is not { } when
            || ask.Want is not ("count" or "list") && !Regex.IsMatch(words, @"\b(added|created|new)\b|^(and|what about|how about)\b", RegexOptions.IgnoreCase))
            return ask;
        return ask with
        {
            When = when,
            Month = 0,
            Want = ask.Want == "other" ? "count" : ask.Want,
            Unsupported = Period.IsOnlyADate(ask.Unsupported) ? "" : ask.Unsupported,
        };
    }

    // ---- a message for the team ----

    private const string WantsToLeaveOne =
        @"\b(leave|take|send|record|pass on)\b[^.?!]{0,25}\bmessage\b|\bmessage (for|to) (the |your )?team\b|\b(tell|let) (the |your )?team\b";
    private const string WantsACall = @"\b(have|ask|get) (someone|somebody|the team|them) (to )?(call|ring|phone|contact) me\b|\bcall me back\b";
    private const string TheMessageItself =
        @"(\bmessage( for the team| to the team)?\s*(:|,? saying( that)?|,? that)|\b(tell|let) (the |your )?team( know)?( that)?)[\s:,]+(?<text>.{4,})$";

    private string? Message(string words)
    {
        bool Is(string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

        if (_s.TakingMessage)
        {
            if (words.TrimEnd('#').All(char.IsAsciiDigit))
                return "Please say your message.";
            // "yes", or asking to leave one without saying it yet, is not the message
            if (Is(@"^(yes|yeah|yep|sure|ok|okay)( please)?\W*$") || Is(WantsToLeaveOne) && !Is(TheMessageItself) && words.Split(' ').Length <= 8)
                return "Sure, go ahead with your message.";
            _s.TakingMessage = false;
            return Is(@"^(no|never ?mind|cancel|forget it|nothing)( thanks| thank you)?\W*$") || _s.Locked && Is(@"^(no[ ,.]*)?(that's all|bye|goodbye)\W*$")
                ? "No problem, I haven't saved anything. " + Then()
                : Keep(words);
        }
        if (_s.OfferedMessage)
        {
            _s.OfferedMessage = false;
            if (Is(@"^(yes|yeah|yep|sure|ok|okay)( please)?\W*$"))
                return GoAhead();
            if (Is(@"^(no|nope|no thanks|no thank you)\W*$"))
            {
                // a verified caller may have more to ask; anyone else has nothing left to do here
                if (_s.Verified)
                    return "No problem. What else would you like to know?";
                Ended = true;
                return "No problem. Thanks for calling. Goodbye.";
            }
        }
        if (Is(WantsACall))
            return Keep(words);
        if (!Is(WantsToLeaveOne))
            return null;
        var said = Regex.Match(words, TheMessageItself, RegexOptions.IgnoreCase);
        return said.Success ? Keep(said.Groups["text"].Value) : GoAhead();
    }

    private string GoAhead()
    {
        _s.NewTurn();
        _s.TakingMessage = true;
        return "Sure, go ahead with your message.";
    }

    private string Keep(string message)
    {
        _s.NewTurn();
        var fields = new Dictionary<string, string>();
        if (_s.Verified)
            fields["name"] = _caller!.FirstName;
        try
        {
            Messages!.Save("message", "project_details", tag, fields, passcode.Length > 0 ? message.Replace(passcode, "[passcode]") : message);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            return "Sorry, I couldn't save your message. " + Then();
        }
        Saved++;
        return "Thanks, I've passed your message to the team. " + Then();
    }

    // what comes after a message depends on how far the caller has got
    private string Then()
    {
        if (_s.Verified)
            return "What else would you like to know?";
        if (_caller is not null && !_s.Locked)
            return "To hear your project details, type your passcode, then press the pound key.";
        Ended = true;
        return "Goodbye.";
    }

    // which project is behind or ahead cannot be told: each one's own figures are given side by side, in name order
    private string Progress() =>
        "I can't tell which project is behind or ahead: there are no project due dates to measure against. " +
        string.Join(" ", _projects.Take(5).Select(p =>
            $"{p.Name}: {(p.Equipment == 0 ? "no equipment is recorded" : $"{p.WithLevel} of {p.Equipment} pieces of equipment have started")}; " +
            $"{(p.Tests == 0 ? "no tests are recorded" : $"{p.Signed} of {p.Tests} tests are signed")}.")) +
        " These are separate counts, not overall progress.";

    private string ProjectStatus(Ask ask, string words)
    {
        if (ask.Project.Length > 0 && Find(ask.Project) is { } named)
            _s.Project = named;
        else if (Regex.IsMatch(words, @"\b(all|every|each|projects)\b", RegexOptions.IgnoreCase))
            _s.Project = null;
        static string Of(Project p) => p.Status.Length > 0 ? $"{p.Name} is {p.Status}" : $"{p.Name} has no status recorded";
        return _s.Project is { } one ? $"{Of(one)}." : $"{string.Join("; ", _projects.Select(Of))}.";
    }

    private string CantDo(string why, Ask ask)
    {
        var about = ask.About is "none" or "projects" ? _s.About : ask.About;
        var offer = $"{why} Would you like the overall total instead?";
        _s.Offer = new Key1FollowUps.Offer("total", _s.Project, offer, $"How many {about} are there?", new Ask("count", about, ask.Project, ask.AllProjects));
        return offer;
    }

    private const string RepeatThat = @"\b(repeat that|say (that|it) again|come again|pardon me|what did you( just)? say)\b|^(sorry,? )?(repeat|pardon)\W*$";

    // turns that only point at something already in the state: yes, no, again, "the second one", "list them", "and Riverbend?"
    private async Task<string?> FromState(string words, CancellationToken ct)
    {
        bool Is(string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

        // yes takes the one thing that was offered
        if (Is(@"^(yes|yeah|yep|sure|ok|okay|next|more|go on)( please)?\W*$"))
        {
            if (_s.Suggested is { } meant)
            {
                _s.NewTurn();
                _s.Project = meant;
                return await Answer($"Tell me about {meant.Name}.", new Ask("overview"), ct);
            }
            if (_s.HasMore && IsSplit(_s.Question!))
                return Ready(await Split(_s.Question!, _s.Shown, ct));
            if (_s.HasMore)
                return await Word("Read me the next ones.", await Items(_s.Question!, _s.Question!.About, _s.Shown, ct), ct);
            if (_s.Offer is { } taken)
            {
                _s.NewTurn();
                _s.Project = taken.Project;
                return await Answer(taken.Meaning, taken.Ask, ct);
            }
            return "Go ahead, what would you like to know?";
        }
        if ((_s.Offer is not null || _s.HasMore) && Is(@"^(no|nope|not now|no thanks|no thank you)\W*$"))
        {
            _s.NewTurn();
            return "No problem. What else would you like to know?";
        }
        if (Is(RepeatThat))
            return _s.Said;
        if (_s.Piece is { } its && Is(@"\btests?\b.*\blevels?\b|\blevels?\b.*\btests?\b") && Is(@"\b(it|its|that|this)\b"))
            return await PieceTests(its, ct);
        if (_s.Piece is { } piece && Is(@"^(and )?(how many (tests|assets) (does|has) (it|that one|that) (have|got)|what (level|model|tag) is (it|that( one)?)( at| on)?|when was (it|that( one)?) added)\W*$"))
            return Detail(piece);
        if (_s.IssueOn is { } onIt && Is(@"^(and )?which project is (it|that)( one)?( on| in| for)?\W*$"))
            return $"It's on {onIt.Name}.";
        if (_s.IssueOn is not null && Is(@"^(and )?when (was|is) (it|that|that one|the issue) (raised|logged|opened|reported)\W*$"))
            return $"It was raised on {_s.IssueRaised}.";
        if (_s.IssueOn is not null && words.Split(' ').Length <= 10 && Is(@"\b(category|due|resolved? by|deadline|be (resolved|fixed|closed))\b")
            && !Is(@"\bissues\b|\b(by|per|each|every) category\b"))
            return _s.IssueMore;
        if (_s.Piece?.GetValueOrDefault("tag") is { Length: > 0 } fullTag && Is(@"\b(full|whole|complete) tag\b"))
            return $"The full tag is {fullTag}.";
        if (_s.Project is { } current && Is(@"^(and |what about |how about )?the other (project|one)s?\W*$"))
        {
            var others = _projects.Where(p => p.Id != current.Id).ToList();
            if (others.Count > 1)
                return $"Which one: {string.Join(" or ", others.Select(p => p.Name))}?";
        }
        if (_s.Listed.Count > 0 && Regex.Match(words, @"^(tell me (more )?about |what about |and )?the (first|second|third|last)( one)?( please)?\W*$", RegexOptions.IgnoreCase) is { Success: true } which)
        {
            var pick = which.Groups[3].Value.ToLowerInvariant() switch { "first" => 1, "second" => 2, "third" => 3, _ => _s.Listed.Count };
            _s.NewTurn();
            return await Answer(words, new Ask("detail", Pick: pick), ct);
        }
        if (_s.Question is not { } last)
            return null;
        if (last.About is "equipment" or "assets" && Is(@"^((can|could) you )?(list|read|name) (them|those|these)( out)?( for me)?( please)?\W*$"))
        {
            _s.NewTurn();
            return await Answer(words, last with { Want = "list" }, ct);
        }
        // the same question about another project
        if (Regex.Match(words, @"^(and|what about|how about)( for| in| on)? (?<name>.+?)\W*$", RegexOptions.IgnoreCase) is { Success: true } also
            && Find(also.Groups["name"].Value) is { } other)
        {
            _s.NewTurn();
            return await Answer(words, last with { Project = other.Name }, ct);
        }
        return null;
    }

    // after an answer from data, one question: the rest of a list if there is more, else what to look at next.
    // It is added here, after the model's words, so the model cannot drop it.
    private string? NextQuestion()
    {
        var answered = _s.Answered;
        _s.Answered = null;
        if (answered is not null)
            _s.FollowUps.Covered(_s.Project, answered);
        if (_s.HasMore)
            return "Want the next ones?";
        if (answered is null)
            return null;
        _s.Offer = _s.CountedFew is { } few ? _s.FollowUps.Those(_s.Project, few)
            : _s.IssueOn is { } on ? _s.FollowUps.WithIssue(on) : null;
        _s.Offer ??= _s.FollowUps.Next(_s.Project, answered, _projects);
        return _s.Offer?.Question;
    }

    private async Task<string> Answer(string words, Ask ask, CancellationToken ct)
    {
        // which project: one named now, else "all" if they said so, else the one already in hand
        if (ask.Project.Length > 0)
        {
            if (Find(ask.Project) is not { } named)
            {
                _s.Suggested = Closest(ask.Project);
                return _s.Suggested is null ? $"I couldn't find that project. You have {Names()}." : $"Did you mean {_s.Suggested.Name}?";
            }
            _s.Project = named;
        }
        // "in total" means all of them even when the model leaves it out; a bare "all" counts only if the model read it that way too
        else if (Regex.IsMatch(words, @"\b(in total|in all|altogether|overall|across (all|my)|all (of )?(my |the )?projects)\b", RegexOptions.IgnoreCase)
            || ask.AllProjects && Regex.IsMatch(words, @"\b(all|total|overall|across|every|altogether)\b", RegexOptions.IgnoreCase))
        {
            _s.Project = null;
        }

        if (ask.Item.Length > 0)
            return await OnePiece(words, ask, ct);

        // "what was added last week?" names no subject: both are counted
        if (ask.When is not null && ask.About == "none" && ask.By.Length == 0 && ask.Type.Length == 0
            && Regex.IsMatch(words, @"\b(added|created|new)\b", RegexOptions.IgnoreCase))
        {
            var counted = ask with { Want = "count" };
            var equipment = await Items(counted, "equipment", 0, ct);
            var assets = await Items(counted, "assets", 0, ct);
            _s.CountedFew = null;
            _s.About = "equipment";
            _s.Question = counted with { About = "equipment", Project = "" };
            return $"{equipment} {assets}";
        }
        // "what was added in October and November?" names no subject: both are told, month by month
        if (ask.By == "month" && ask.About == "none")
        {
            var both = ask with { Month = 0 };
            var pieces = await Split(both with { About = "equipment" }, 0, ct);
            var items = await Split(both with { About = "assets" }, 0, ct);
            _s.HasMore = false;
            return $"{pieces} {items}";
        }
        if (ask.Pick > 0)
        {
            if (ask.Pick > _s.Listed.Count)
                return "I didn't read out that many. Which one do you mean?";
            _s.Answered = "item";
            var picked = _s.Listed[ask.Pick - 1];
            _s.Piece = picked;
            return await Word(words, Detail(picked), ct);
        }
        if (ask.Want == "start_date")
        {
            _s.Question = ask with { Project = "" };
            if (_s.Project is not { } p)
                return $"Which project: {Names()}?";
            _s.Answered = "start";
            return await Word(words, p.Started is { } on ? $"{p.Name} started on {Date(on)}." : $"No start date is recorded for {p.Name}.", ct);
        }
        if (ask.About == "projects")
        {
            _s.Answered = "projects";
            return await Word(words, $"You have {Count(_projects.Count, "project")}: {Names()}.", ct);
        }
        if (ask.Want == "overview" && ask.About == "none")
        {
            _s.Question = ask with { Project = "" };
            _s.Answered = "overview";
            return await Word(words, _s.Project is null ? Totals($"You have {Count(_projects.Count, "project")}: {Names()}. In all there are") : Overview(_s.Project), ct);
        }
        // something Key 1 cannot help with: a message for the team is offered
        if (ask.Want == "other" && ask.About == "none" && ask.By.Length == 0 && Messages is not null && OffTopic.IsAsking(words))
        {
            _s.OfferedMessage = true;
            return OffTopic.Offer;
        }
        if (ask.Want == "other" && ask.About == "none" && ask.By.Length == 0)
            return await Talk("The caller is verified. You can tell them about the equipment, assets, tests and open issues on their projects, " +
                "and you can only read, not change. If they ask for something else, say you don't have it." +
                (Messages is null ? "" : " They can also leave a message for the team."),
                words, "I can help with the equipment, assets, tests and issues on your projects. What would you like to know?", ct);

        if (ask.About != "none")
            _s.About = ask.About;
        _s.Question = ask with { About = _s.About, Project = "", Kind = _s.About == "tests" ? ask.Kind : "" };
        if (_s.Question is { Kind: "asset", State: "failed" } or { Kind: "asset", By: "failed" })
            return "Failed results are only recorded for equipment tests, not asset tests.";
        if (!Key1Understanding.CanAnswer(_s.Question))
            return CantDo($"I can't filter or break down the {_s.About} that way.", _s.Question);
        if (IsSplit(_s.Question))
        {
            if (_s.Question.By == "project" && ask.Project.Length == 0)
                _s.Project = null;   // one line a project needs all of them
            // the follow-up stays with the subject that was split
            _s.Answered = By(_s.Question) == "failed" ? "failed" : _s.About switch { "assets" => "count:assets", "equipment" => "count:equipment", var other => other };
            return Ready(await Split(_s.Question, 0, ct));
        }
        _s.Answered = Topic(ask, _s.About);
        var answer = _s.About switch
        {
            "tests" => await TestsAnswer(ask, ct),
            "issues" => await Issues(words, ct),
            _ => await Items(_s.Question, _s.About, 0, ct),
        };
        return await Word(words, answer, ct);
    }

    // one particular piece, looked up by its tag or name
    private async Task<string> OnePiece(string words, Ask ask, CancellationToken ct)
    {
        var asked = ask.Item.TrimEnd('.', '?');
        var text = Regex.Replace(ask.Item.ToLowerInvariant(), "[^a-z0-9]", "");
        if (text.Length < 3)
            return "Which piece do you mean? Say its tag.";
        // "ATS 8" is stored as ATS08
        var padded = Regex.Replace(text, @"(?<=[a-z])(\d)$", "0$1");
        IReadOnlyList<Row> rows = [];
        // the project in hand first; then all of them, unless the caller named one just now
        string[] places = _s.Project is not { } inHand ? ["0"] : ask.Project.Length > 0 ? [inHand.Id] : [inHand.Id, "0"];
        foreach (var place in places)
        {
            rows = await _data.FindAsync(_caller!, place, text, ct);
            if (rows.Count == 0 && padded != text)
                rows = await _data.FindAsync(_caller!, place, padded, ct);
            if (rows.Count > 0)
                break;
        }
        if (rows.Count == 0)
            return $"I found no equipment called {asked} {(ask.Project.Length > 0 ? Where() : "on your projects")}.";

        _s.About = "equipment";
        _s.Listed = rows;
        var total = int.Parse(rows[0]["matches"]!);
        // one match, or one whose tag fits better than all the others
        if (total == 1 || rows[0]["rank"] != "2" && (rows.Count == 1 || rows[1]["rank"] != rows[0]["rank"]))
        {
            _s.Project = _projects.FirstOrDefault(p => p.Name == rows[0]["project"]) ?? _s.Project;
            _s.Piece = rows[0];
            if (ask.About == "tests" && (ask.ByLevel || ask.By == "level"))
                return await PieceTests(rows[0], ct);
            _s.Answered = "item";
            return await Word(words, Detail(rows[0]), ct);
        }
        var some = string.Join("; ", Named(rows).Zip(rows, (named, r) => $"{named}, on {r["project"]}"));
        return $"{total} pieces of equipment match {asked}. {(total > rows.Count ? $"The first {rows.Count} are" : "They are")}: {some}. Which one do you mean?";
    }

    private async Task<string> PieceTests(Row piece, CancellationToken ct)
    {
        var rows = await _data.PieceTestsAsync(_caller!, piece["id"]!, ct);
        var name = $"{piece["name"]}{(Tag(piece["name"], piece["tag"]) is { Length: > 0 } code ? $", {code}" : "")}";
        if (rows.Count == 0)
            return $"There are no tests on {name}.";
        var signed = rows.Sum(r => int.Parse(r["signed"]!));
        return $"The tests on {name}: {Join(rows.Select(r => $"{r["tests"]} at {r["level"]}"))}, {None(signed)} of them signed.";
    }

    // the model words it, given the answer and the summary of what is being talked about
    private async Task<string> Word(string question, string answer, CancellationToken ct)
    {
        var facts = string.Join("\n", (_s.Project is null ? _projects : [_s.Project]).Select(Overview));
        // tags that are being read out must survive the rewording
        var tags = _s.Listed.Select(r => Tag(r.GetValueOrDefault("name"), r.GetValueOrDefault("tag"))).Where(t => t.Length > 0 && answer.Contains(t));
        await Wait();
        Func<string, Task>? speak = SayPart is null ? null : async sentence =>
        {
            _spoken.Add(sentence);
            await SayPart(sentence);
        };
        var said = await Key1Wording.SayAsync(model, question, answer, facts, tags, _projects.Select(p => p.Name), tag, ct, speak);
        return Ready(said);
    }

    // the reply, with the one question that follows it
    private string Ready(string said) => NextQuestion() is { } next ? $"{said} {next}" : said;

    // the tests by level already have their own answer; everything else split into groups comes through Split
    private static string By(Ask ask) => ask.By.Length > 0 ? ask.By : ask.ByLevel ? "level" : "";
    private static bool IsSplit(Ask ask) => By(ask) is { Length: > 0 } by && !(ask.About == "tests" && by == "level");

    // groups, five at a time, said exactly as read: a list this long is not worth rewording
    private async Task<string> Split(Ask ask, int skip, CancellationToken ct)
    {
        var by = By(ask);
        var type = Kind(ask.Type);
        var rows = await _data.SplitAsync(_caller!, _s.Project?.Id ?? "0", ask.About, by, Search(type), ask.State, ask.Level, ask.Month, ask.When, skip, ct, ask.Kind);
        var total = rows.Count == 0 ? 0 : int.Parse(rows[0]["matches"]!);
        _s.Listed = [];
        _s.Shown = skip + rows.Count;
        _s.HasMore = _s.Shown < total;
        if (rows.Count == 0)
            return skip > 0 ? "That's all of them." : by == "failed" ? $"No failed equipment tests are recorded {Where()}."
                : $"I found no {ask.About}{(ask.When is null ? "" : $" added {ask.When.Said}")} {Where()}.";

        var items = string.Join("; ", rows.Select(r =>
        {
            int n = int.Parse(r["n"]!), extra = int.Parse(r["extra"] ?? "0");
            return by switch
            {
                "failed" => $"{Piece(r["label"])}, {Count(n, "failed item")}",
                "equipment" => $"{Piece(r["label"])}, {Count(n, "issue")}, {None(extra)} open",
                _ => $"{r["label"]}: {n}",
            };
        }));
        var tests = ask.Kind.Length > 0 ? $"{ask.Kind} tests" : "tests";
        var what = ask.About == "issues" ? by == "project" && ask.State.Length > 0 ? $"{ask.State} issues" : "issues"
            : ask.State == "signed" ? $"signed {tests}" : type.Length > 0 ? Many(type) : ask.About == "tests" ? tests : ask.About;
        if (ask.When is { } when)
            what += $" {(ask.About == "issues" ? "raised" : "added")} {when.Said}";
        var intro = skip > 0 ? "" : by switch
        {
            "failed" => $"{total} {(total == 1 ? "piece of equipment has" : "pieces of equipment have")} failed test items {Where()}. ",
            "equipment" => $"{total} {(total == 1 ? "piece of equipment has" : "pieces of equipment have")} issues {Where()}. ",
            "kind" => $"The {what} {Where()} by type: ",
            "category" => $"There {(total == 1 ? "is 1" : $"are {total}")} {(ask.About == "assets" ? "asset" : "equipment")} {(total == 1 ? "category" : "categories")} {(ask.When is null ? "" : $"added {ask.When.Said} ")}{Where()}: ",
            _ => $"The {what} {Where()} by {by}: ",
        };
        return $"{intro}{items}.";
    }

    // written with a capital or a figure, and not part of any kind the caller has
    private bool IsMakeOrModel(string type) =>
        type != "UPS" && (type.Any(char.IsAsciiDigit) || char.IsUpper(type[0])) && !_kinds.Any(k => k.Contains(type, StringComparison.OrdinalIgnoreCase));

    // the kind the caller named, in the singular: "switches" is "switch", "accessories" is "accessory"
    private static string Kind(string type)
    {
        var one = Regex.Replace(type.Trim(), @"^(equipment|assets?|pieces?|tests?)$", "", RegexOptions.IgnoreCase);
        if (one.Equals("ups", StringComparison.OrdinalIgnoreCase))
            return "UPS";
        one = Regex.Replace(one, @"ies$", "y", RegexOptions.IgnoreCase);
        return Regex.IsMatch(one, @"(ch|sh|x|ss)es$", RegexOptions.IgnoreCase) ? one[..^2] : Regex.Replace(one, @"(?<!s)s$", "", RegexOptions.IgnoreCase);
    }

    // what the database is searched for: a final y is left off so both "accessory" and "accessories" match, and UPS is stored spelt out
    private static string Search(string kind) =>
        kind == "UPS" || kind.Contains("uninterrupt", StringComparison.OrdinalIgnoreCase) ? "uninterrupt"
        : Regex.Replace(kind, @"(?<=[^aeiou ])y$", "", RegexOptions.IgnoreCase);

    private static string Many(string kind) =>
        kind == "UPS" ? "UPS units"
        : Regex.IsMatch(kind, @"[^aeiou ]y$", RegexOptions.IgnoreCase) ? kind[..^1] + "ies"
        : Regex.IsMatch(kind, @"(ch|sh|x|ss)$", RegexOptions.IgnoreCase) ? kind + "es" : kind + "s";

    private async Task<string> Verify(string words, CancellationToken ct)
    {
        var keys = words.TrimEnd('#');
        if (keys.Length == 0 || !keys.All(char.IsAsciiDigit))
        {
            // a passcode said aloud never goes to the model
            if (Regex.IsMatch(words, SpokenDigits, RegexOptions.IgnoreCase))
                return "For your security, please don't say the passcode aloud. Type it on the keypad, then press the pound key.";
            // anything else spoken: the model answers it. It is not told the name: the number alone does not prove who is calling
            return await Talk($"The caller has not typed their passcode yet. Before it, you can share nothing at all about their projects. " +
                $"The passcode has {passcode.Length} digits and is typed on the phone keypad, followed by the pound key; it is never said aloud. " +
                "You cannot send, reset or skip it. Only if they say they don't have it or forgot it, tell them to ask their system administrator.",
                words, "I need your passcode first. Please type it on the keypad, then press the pound key.", ct);
        }
        // an entry of the wrong length is a slip of the finger: it costs no try
        if (passcode.Length > 0 && keys.Length != passcode.Length)
            return $"Please type your {passcode.Length}-digit passcode, then press the pound key.";
        if (passcode.Length == 0 || keys != passcode)
        {
            if (++_s.Tries < MaxTries)
                return "That passcode didn't match. Please try again.";
            if (Messages is null)
            {
                Ended = true;
                return "Sorry, that passcode didn't match. Goodbye.";
            }
            _s.Locked = _s.TakingMessage = true;
            return "Sorry, that passcode didn't match, so I can't share project details on this call. If you'd like to leave a message for the team, tell me what it is.";
        }
        _projects = await _data.ProjectsAsync(_caller!, ct);
        var categories = await _data.CategoriesAsync(_caller!, ct);
        _kinds = categories.Select(r => r["name"]).OfType<string>().Distinct().ToList();
        _names = $"The caller's projects: {string.Join("; ", _projects.Select(p => p.Stored))}." + string.Concat(
            categories.GroupBy(r => r["what"]).Select(g => $"\n{g.Key} categories: {string.Join("; ", g.Select(r => r["name"]))}."));
        _s.Verified = true;
        return $"You're verified, {_caller!.FirstName}. You have {Count(_projects.Count, "project")} with {Count(_projects.Sum(p => p.Equipment), "piece")} of equipment " +
               $"and {Count(_projects.Sum(p => p.Assets), "asset")}. What would you like to know?";
    }

    private async Task<string> Talk(string situation, string words, string fallback, CancellationToken ct)
    {
        var said = await Key1Wording.TalkAsync(model, situation, _talk, words, fallback, tag, ct);
        _talk.AddRange([ChatMessage.User(words), ChatMessage.Assistant(said)]);
        return said;
    }

    // what exactly was answered: the follow-up is chosen from it
    private static string Topic(Ask ask, string about) => about switch
    {
        "issues" => "issues",
        "tests" => ask.ByLevel || ask.Level > 0 ? "bylevel" : ask.State == "signed" ? "signed" : "tests",
        _ when ask.Want == "list" => $"list:{about}",
        "equipment" when ask.State == "started" => "started",
        "equipment" when ask.State == "no_level" => "nolevel",
        "equipment" when ask.Level > 0 => "level1",
        _ => $"count:{about}",
    };

    // ---- answers ----

    // the tag as worth saying. Many tags are only the name again with dashes, often cut short: those are left out.
    // One that starts with the name and goes on is said from where it differs.
    private static string Tag(string? name, string? tag) => SpokenNames.Tag(Rest(name, tag));

    // "name, tag" for each row; two that would sound the same are told apart by where they are
    private static IReadOnlyList<string> Named(IReadOnlyList<Row> rows)
    {
        var said = rows.Select(r =>
        {
            var name = !string.IsNullOrWhiteSpace(r["name"]) ? r["name"]! : $"an unnamed {r.GetValueOrDefault("category") ?? "item"}";
            return Tag(r["name"], r["tag"]) is { Length: > 0 } code ? $"{name}, {code}" : name;
        }).ToList();
        return said.Select((s, i) => said.Count(x => x == s) > 1 && SpokenNames.Place(rows[i]["tag"] ?? "") is { Length: > 0 } place ? $"{s} at {place}" : s).ToList();
    }

    // the part of the tag that says more than the name does
    private static string Rest(string? name, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return "";
        static string Bare(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]", "");
        string said = Bare(name ?? ""), written = Bare(tag);
        if (said.StartsWith(written, StringComparison.Ordinal))
            return "";
        if (said.Length == 0 || !written.StartsWith(said, StringComparison.Ordinal))
            return tag;
        var at = 0;
        for (var left = said.Length; left > 0; at++)
            if (char.IsAsciiLetterOrDigit(tag[at]))
                left--;
        return tag[at..].Trim(' ', '-', '_', ':', '.');
    }

    // "name, tag" as one text from the database
    private static string Piece(string? label)
    {
        var text = label ?? "";
        var comma = text.LastIndexOf(", ", StringComparison.Ordinal);
        if (comma < 0)
            return text;
        var name = text[..comma];
        return Tag(name, text[(comma + 2)..]) is { Length: > 0 } code ? $"{name}, {code}" : name;
    }

    // a project in two sentences, the way a person would say it: what there is none of is not read out as a zero
    private string Overview(Project p)
    {
        var equipment = p.Equipment == 0 ? "no equipment yet"
            : $"{Count(p.Equipment, "piece")} of equipment, " + (p.WithLevel == 0 ? "none of them started yet"
                : p.WithLevel == p.Equipment ? "all of them started"
                : $"with {p.WithLevel} started and {p.Equipment - p.WithLevel} still to start");
        var has = new List<string>();
        var none = new List<string>();
        if (p.Assets > 0) has.Add(Count(p.Assets, "asset")); else none.Add("assets");
        if (p.Tests > 0) has.Add($"{Count(p.Tests, "test")}{(p.Signed == 0 ? " with none signed yet" : $" with {p.Signed} signed")}"); else none.Add("tests");
        if (p.OpenIssues > 0) has.Add(Count(p.OpenIssues, "open issue")); else none.Add("open issues");
        var missing = none.Count > 1 ? $"{string.Join(", ", none.SkipLast(1))} or {none[^1]}" : none.FirstOrDefault();
        var rest = has.Count == 0 ? $"There are no {missing} yet."
            : $"It also has {Join(has)}{(missing is null ? "" : $", but no {missing} yet")}.";
        return $"{p.Name} has {equipment}. {rest}{(p.Status.Length > 0 ? $" Its status is {p.Status}." : "")}";
    }

    private string Totals(string intro) =>
        $"{intro} {_projects.Sum(p => p.Equipment)} pieces of equipment, {_projects.Sum(p => p.Assets)} assets and {_projects.Sum(p => p.Tests)} tests.";

    private async Task<string> TestsAnswer(Ask ask, CancellationToken ct)
    {
        var where = Where();
        var test = ask.Kind.Length > 0 ? $"{ask.Kind} test" : "test";
        if (ask.ByLevel || ask.Level > 0)
        {
            var rows = await _data.TestsByLevelAsync(_caller!, _s.Project?.Id ?? "0", ct, ask.Kind);
            if (ask.Level > 0)
                rows = rows.Where(r => r["level"] == $"Level {ask.Level}").ToList();
            return rows.Count == 0 ? $"There are no {test}s at that level {where}."
                : $"The {test}s {where}: {Join(rows.Select(r => $"{r["tests"]} at {r["level"]}"))}.";
        }
        var tests = _s.Project?.Tests ?? _projects.Sum(p => p.Tests);
        var signed = _s.Project?.Signed ?? _projects.Sum(p => p.Signed);
        if (ask.Kind.Length > 0)
        {
            var rows = await _data.TestsByLevelAsync(_caller!, _s.Project?.Id ?? "0", ct, ask.Kind);
            (tests, signed) = (rows.Sum(r => int.Parse(r["tests"]!)), rows.Sum(r => int.Parse(r["signed"]!)));
        }
        return tests == 0 ? $"There are no {test}s {where}."
            : ask.State == "signed" ? $"{(signed == 0 ? "None" : signed.ToString())} of the {tests} {test}s {where} are signed."
            : $"There are {Count(tests, test)} {where}, {None(signed)} of them signed.";
    }

    // all issues, counted by status, unless one status was asked for; then the newest of them
    private async Task<string> Issues(string words, CancellationToken ct)
    {
        var (status, word) = _s.Question?.State switch
        {
            "open" => ("Open", "open "),
            "closed" => ("Closed", "closed "),
            "pending" => ("Pending Verification", "pending "),
            _ => ("", ""),
        };
        var asked = _s.Question;
        var raised = asked?.When is { } period ? $" raised {period.Said}"
            : asked?.Month is > 0 and <= 12 ? $" raised in {CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(asked.Month)}" : "";
        var rows = await _data.IssuesAsync(_caller!, _s.Project?.Id ?? "0", status, asked?.Month ?? 0, asked?.When, ct);
        if (rows.Count == 0)
            return $"There are no {word}issues{raised} {Where()}.";
        var first = rows[0];
        _s.IssueOn = _projects.FirstOrDefault(p => p.Name == first["project"]);
        _s.IssueRaised = Date(first["raised"]);
        var total = int.Parse(first["matches"]!);
        var on = first["equipment"] is { Length: > 0 } e ? $" on {e}" : "";
        var split = "";
        if (status.Length == 0 && total > 1)
        {
            var groups = await _data.IssueStatusesAsync(_caller!, _s.Project?.Id ?? "0", asked?.Month ?? 0, asked?.When, ct);
            split = $": {Join(groups.Select(g => $"{g["n"]} {g["label"]?.ToLowerInvariant()}"))}";
        }
        var category = first.GetValueOrDefault("category") is { Length: > 0 } c ? $"Its category is {c.Trim()}" : "It has no category recorded";
        var due = DateTime.TryParse(first.GetValueOrDefault("resolve_by"), CultureInfo.InvariantCulture, out var by) && by.Year > 2000
            ? $"it's to be resolved by {Date(by)}" : "there is no date to resolve it by";
        _s.IssueMore = $"{category}, and {due}.";
        var more = Regex.IsMatch(words, @"\b(category|due|resolve|deadline)", RegexOptions.IgnoreCase) ? " " + _s.IssueMore : "";
        var its = status.Length == 0 && total == 1 && first.GetValueOrDefault("status") is { Length: > 0 } s ? $", and it's {s.ToLowerInvariant()}" : "";
        return $"There {(total == 1 ? $"is 1 {word}issue" : $"are {total} {word}issues")}{raised} {Where()}{split}. {(total == 1 ? "It is" : "The newest is")} on {first["project"]}: " +
               $"{first["issue"]?.TrimEnd('.')}{on}, raised {Date(first["raised"])}{its}.{more}";
    }

    // equipment or assets: a count, or three at a time
    private async Task<string> Items(Ask ask, string about, int skip, CancellationToken ct)
    {
        var type = Kind(ask.Type);
        var rows = about == "assets"
            ? await _data.AssetsAsync(_caller!, _s.Project?.Id ?? "0", Search(type), ask.Month, ask.When, skip, ct)
            : await _data.EquipmentAsync(_caller!, _s.Project?.Id ?? "0", Search(type), ask.State, ask.Level, ask.Month, ask.When, skip, ct, ask.Newest);
        // a kind no equipment has may be a kind of asset ("pipe accessories"): look there before saying there are none
        if (rows.Count == 0 && skip == 0 && about == "equipment" && type.Length > 0 && ask.State.Length == 0 && ask.Level == 0)
        {
            var assets = await _data.AssetsAsync(_caller!, _s.Project?.Id ?? "0", Search(type), ask.Month, ask.When, 0, ct);
            if (assets.Count > 0)
            {
                (rows, about, _s.About) = (assets, "assets", "assets");
                _s.Question = ask with { About = "assets" };
                ask = _s.Question;
            }
        }
        var total = rows.Count == 0 ? 0 : int.Parse(rows[0]["matches"]!);
        // how many lines the list has: assets are one line a name, equipment one a piece
        var lines = rows.Count > 0 && about == "assets" ? int.Parse(rows[0]["names"]!) : total;
        _s.HasMore = false;

        var things = total == 1 ? "piece of equipment" : "pieces of equipment";
        var what = type.Length == 0 ? about == "assets" ? (total == 1 ? "asset" : "assets") : things
            // a make or a model is not a kind of thing: "12 Vertiv pieces of equipment", not "12 Vertivs"
            : about == "equipment" && IsMakeOrModel(type) ? $"{type} {things}" : total == 1 ? type : Many(type);
        if (ask.State == "started") what += " that have started";
        if (ask.State == "no_level") what += total == 1 ? " that hasn't started yet" : " that haven't started yet";
        if (ask.State == "with_assets") what += " that have assets";
        if (ask.State == "without_assets") what += " with no assets";
        if (ask.Level > 0) what += $" at Level {ask.Level}";
        if (ask.Month is > 0 and <= 12) what += $" added in {CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(ask.Month)}";
        if (ask.When is { } when) what += $" added {when.Said}";

        if (total == 0)
            return skip > 0 ? "That's all of them." : $"I found no {what} {Where()}.";
        var counted = $"There {(total == 1 ? "is" : "are")} {total} {what} {Where()}.";
        if (ask.Want != "list" && skip == 0)
        {
            if (type.Length > 0 || ask.Month > 0 || ask.When is not null)
                _s.CountedFew = ask with { Want = "list" };
            return counted;
        }

        _s.Listed = rows;
        _s.Shown = skip + rows.Count;
        _s.HasMore = _s.Shown < lines;
        // the tag is what tells two pieces with the same name apart
        // pieces that cannot be told apart are said once, with how many
        var names = string.Join("; ", about != "assets" ? Named(rows).GroupBy(n => n).Select(g => g.Count() > 1 ? $"{g.Count()} of {g.Key}" : g.Key) : rows.Select(r =>
        {
            var name = !string.IsNullOrWhiteSpace(r["name"]) ? r["name"]! : $"an unnamed {r.GetValueOrDefault("category") ?? "item"}";
            return r["copies"] == "1" ? name : $"{r["copies"]} of {name}";
        }));
        // three read out of many must not sound like all there are
        var few = rows.Count switch { 1 => "one", 2 => "two", _ => "three" };
        var lead = skip > 0 ? $"The next {(rows.Count == 1 ? "one is" : $"{few} are")}"
            : _s.HasMore ? $"The {(ask.Newest ? "newest" : "first")} {few} are"
            : rows.Count == 1 ? "It is" : "They are";
        return $"{(skip == 0 ? counted + " " : "")}{lead}: {names}.";
    }

    private static string Detail(Row r) =>
        r.ContainsKey("tag")
            ? $"{r["name"]}{(Tag(r["name"], r["tag"]) is { Length: > 0 } code ? $", tag {code}," : "")} is on {r["project"]}. " +
              $"{(r["level"] is { Length: > 0 } level ? $"It's at {level}" : "It hasn't started yet")}{(r["model"] is { Length: > 0 } m ? $", and the model is {m}" : "")}. " +
              $"It was added on {Date(r["added"])} and has {Count(int.Parse(r["assets"]!), "asset")} and {Count(int.Parse(r["tests"]!), "test")}."
            : r["copies"] == "1" ? $"{r["name"]}, {r["category"] ?? "no category"}, on {r["project"]}, added {Date(r["added"])}."
            : $"There are {r["copies"]} of {r["name"]}, {r["category"] ?? "no category"}, on {r["project"]}, the newest added {Date(r["added"])}.";

    // ---- projects and wording ----

    private static string Plain(string s) => Regex.Replace(s.ToLowerInvariant(), @"'s\b|\bprojects?\b|\bthe\b|[^a-z0-9]", "");

    // a project is named if what the caller said is part of its name, and of only one name
    private Project? Find(string said)
    {
        var wanted = Plain(said);
        var hits = _projects.Where(p => wanted.Length > 2 && Plain(p.Stored).Contains(wanted)).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    // a misheard name: the one project with a word at most a third of its letters away
    private Project? Closest(string said)
    {
        var wanted = Plain(said);
        return _projects
            .Select(p => (p, d: p.Stored.Split(' ', '(', ')').Where(w => w.Length > 3).Select(w => Distance(Plain(w), wanted)).DefaultIfEmpty(99).Min()))
            .Where(x => x.d <= Math.Max(1, wanted.Length / 3)).OrderBy(x => x.d).Select(x => x.p).FirstOrDefault();
    }

    // "tell me about the revert back" sounds like Riverbend: the same first letter and about the same consonants
    private Project? SoundsLike(string words)
    {
        var said = Regex.Match(words, @"\babout (?:(?:the|my|our) )?(?<name>[a-z' ]{6,30}?)\W*$", RegexOptions.IgnoreCase);
        var name = said.Groups["name"].Value;
        if (!said.Success || Regex.IsMatch(name, @"\b(projects?|equipment|assets?|tests?|issues?|it|them|that|this|those|you|everything|status|all|more|one)\b", RegexOptions.IgnoreCase))
            return null;
        static string Bones(string s) => Regex.Replace(Plain(s), "(?<!^)[aeiouyhw]", "");
        var heard = Bones(name);
        if (heard.Length < 4)
            return null;
        return _projects
            .Select(p => (p, d: p.Stored.Split(' ', '(', ')').Where(w => w.Length > 4).Select(Bones).Where(b => b.Length >= 4 && b[0] == heard[0])
                .Select(b => (double)Distance(b, heard) / Math.Max(b.Length, heard.Length)).DefaultIfEmpty(9).Min()))
            .Where(x => x.d <= 0.45).OrderBy(x => x.d).Select(x => x.p).FirstOrDefault();
    }

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
                (corner, row[j]) = (row[j], Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), corner + (a[i - 1] == b[j - 1] ? 0 : 1)));
        }
        return row[b.Length];
    }

    private string Names() => Join(_projects.Select(p => p.Name));
    private string Where() => _s.Project is null ? "across all your projects" : $"on {_s.Project.Name}";
    private static string Join(IEnumerable<string> items) => items.ToList() is var l && l.Count > 1 ? $"{string.Join(", ", l[..^1])} and {l[^1]}" : l.FirstOrDefault() ?? "";
    private static string Count(int n, string thing) => $"{(n == 0 ? "no" : n.ToString())} {thing}{(n == 1 ? "" : "s")}";
    private static string None(int n) => n == 0 ? "none" : n.ToString();
    private static string Date(DateTime d) => d.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
    private static string Date(string? s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, out var d) ? Date(d) : "on an unknown date";
}
