using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Issues;

// The talk about reporting a problem on one call, for a VERIFIED caller only (the flows call this after the passcode). It works from the words alone, with
// no model: what the caller says is kept as they said it, read back, and nothing is sent or created without a yes.
// Two uses: a new issue on a project, started by asking for one; or (app: true) a problem with the app itself, started by the app support key.
public sealed class IssueTalk(IssueDesk issues, string realm, string callSid, string passcode, string tag, bool app = false)
{
    private enum At { Nothing, Project, Description, Step, Level, Confirm }

    private string Else => app ? "Is there anything else to report?" : "What else would you like to know?";
    private const string AskProject = "Which project is it on?";
    private const string AskWhat = "What is wrong? Tell me in a sentence or two.";
    private const string AskLevel = "How serious is it: low, medium or high?";
    private const int PageSize = 5;
    private const int MaxMisses = 3;

    private const string YesWords = @"^\W*(yes|yeah|yep|yup|sure|ok|okay|please( do| send| create)?|go ahead|send it|create it|do it)\b";
    private const string Drop = @"^\W*(cancel|never ?mind|forget (it|that)|stop|leave it)\b|^\W*(no|nope)( thanks| thank you)?\W*$|\b(don'?t|do not) (create|send|save)\b";
    private const string Problem = "issue|problem|fault|bug|error|crash|ticket";
    private const string Start =
        @"\b(report|raise|log|create|add|register)(ing)? (a|an|another|new|one)( new)?( (project|site|app|application|software|safety))? (" + Problem + @")\b";
    // "there is something wrong on site": a report when it names a project, or says site or project
    private const string Wrong = @"\b(something('s| is)? wrong|(there('s| is)|i (have|found|see|noticed)) (a |an )?(" + Problem + @")) (on|at|in) (the |my |our )?";
    private const string Asking = @"^\W*(how|what|when|who|which|why|did|has|have|was|were|is there|are there|any|do|does)\b";
    private const string AppWord = @"app|application|software|website|portal|dashboard|log ?in|sign ?in|\w+ page";
    // a question about the data, asked in the middle of a report: the flow answers it and the report waits
    private string SideQuestion => $@"^\W*(how (many|much)|(what('s| is| are)|show me|tell me|read me|list) (the |my |all )?({Realm.Project!.Topics}))\b";
    // "Is that right?" answered with right or correct; and a plain no (or "that's wrong") to it, which says the problem again
    private const string Right = @"^\W*((yes|yeah|yep)\W+)?((that'?s|that is|it'?s|it is) )?(right|correct|exactly)\W*$";
    private const string NotRight = @"^\W*(no|nope|nah)\W*$|^\W*(no\W+)?((that'?s|that is|it'?s|it is) )?(wrong|not right|not correct|incorrect)\W*$";
    private const string Changing =@"^\W*(no|nope)\b|\b(change|wrong|instead|actually|correct|update|not)\b";
    // asking again for the number of what was just sent or created
    private const string AskNumber = @"\b(reference|ticket)( number)?\b|\b(what|repeat|say)\b[^.?!]{0,30}\b(that|the|my) number\b";
    private const string Safety = @"\b(safety|unsafe|danger\w*|hazard\w*|injur\w*)\b";

    private At _at;
    private string _description = "", _level = "";
    private bool _safety;
    private Choice? _project;
    private readonly List<(IssueStep Step, Choice Pick)> _picks = [];
    private IReadOnlyList<Choice> _choices = [];    // what the current question picks from
    private int _shown;                             // how many of them have been read out
    private int _misses;
    private int? _redo;                             // the one question being answered again after the read back
    private string _reminder = "";                  // said after the answer to a question asked in the middle of a report
    private string _given = "";                     // the number given for the last report of this call, for "what was it?"

    private IssueRealm Realm => issues.Catalog.Realm(realm)!;
    public bool Active => _at != At.Nothing;

    private static bool Is(string words, string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

    private string Apps => $"{AppWord}|{Regex.Escape(Realm.App)}";

    private int Current => _redo ?? _picks.Count;

    // what to add to the flow's answer when the report is still waiting; empty otherwise
    public string TakeReminder()
    {
        var reminder = _reminder;
        _reminder = "";
        return reminder;
    }

    // a problem with the app is not taken here: it is for the app support key
    private bool MentionsApp(string words) => Is(words, $@"\b({AppWord}|{Regex.Escape(Realm.App)})\b");

    // is this the start of a new issue on a project?
    private bool Wants(string words, IReadOnlyList<Choice> projects) => !app && !Is(words, Asking) && !MentionsApp(words) && issues.CanCreate(realm)
        && (Is(words, Start) || Is(words, Wrong + $@"({Realm.Project!.Words})\b") || Is(words, Wrong) && Pick(words, projects, []) is not null);

    // true when HandleAsync would answer these words
    public bool Takes(string words) => Active || Again(words) is not null || Wants(words, []);

    // the number again, after a report; null when that is not what was asked
    public string? Again(string words) => !Active && _given.Length > 0 && Is(words, AskNumber) && !Is(words, Start) ? $"{_given} {Else}" : null;

    public void Reset()
    {
        (_at, _description, _level, _safety, _project, _choices, _shown, _misses, _redo, _reminder) = (At.Nothing, "", "", false, null, [], 0, 0, null, "");
        _picks.Clear();
    }

    // a problem with the app: asks what is wrong
    public async Task<string> StartAsync(string userId, CancellationToken ct)
    {
        Reset();
        if (!issues.CanMail(realm))
            return $"Sorry, I can't report a problem with the app on this line. {Else}";
        if (await issues.OverLimitAsync(userId, tag, ct))
            return $"You've reported the most I can take for today. {Else}";
        _at = At.Description;
        return $"I'll send it to the support team. {AskWhat}";
    }

    // null: not about a report, the flow goes on as usual
    public async Task<string?> HandleAsync(string words, string userId, IReadOnlyList<Choice> projects, Choice? current, CancellationToken ct)
    {
        if (!Active)
            return Again(words) ?? (Wants(words, projects) ? await ForProject(words, userId, projects, ct) : null);

        if (Is(words, @"\b(bye|goodbye|hang up)\b") && words.Split(' ').Length <= 6)
        {
            Reset();
            return null;
        }
        if (app && _at == At.Confirm && Is(words, NotRight))
        {
            _at = At.Description;
            _misses = 0;
            return "Okay, tell me again what is wrong.";
        }
        if (Is(words, Drop))
        {
            Reset();
            return $"No problem, I haven't {(app ? "sent" : "created")} anything. {Else}";
        }
        if (words.TrimEnd('#').All(char.IsAsciiDigit) || Is(words, @"^\W*(sorry,? )?(repeat|pardon|come again|say (that|it) again)\b"))
            return Question();
        if (!app && Is(words, SideQuestion))
        {
            _reminder = _at == At.Confirm ? " The issue is not created yet. Shall I create it?" : $" To go on with your report: {Question()}";
            return null;
        }

        return _at switch
        {
            At.Project => await TakeProject(words, projects, current, ct),
            At.Description => await TakeDescription(words, ct),
            At.Step => await TakeStep(words, ct),
            At.Level => TakeLevel(words),
            _ => await Confirm(words, userId, projects, ct),
        };
    }

    private async Task<string> ForProject(string words, string userId, IReadOnlyList<Choice> projects, CancellationToken ct)
    {
        Reset();
        _safety = Is(words, Safety);
        if (!await issues.AllowedAsync(realm, userId, tag, ct))
            return $"Your account can't add project issues. {Else}";
        if (await issues.OverLimitAsync(userId, tag, ct))
            return $"You've reported the most I can take for today. {Else}";
        if (projects.Count == 0)
            return $"There's no project on your account to add it to. {Else}";
        _choices = projects;
        if ((Pick(words, projects, []) ?? (projects.Count == 1 ? projects[0] : null)) is { } named)
            return await On(named, $"A new issue on {named.Said}.", ct);
        _at = At.Project;
        return AskProject;
    }

    private async Task<string> TakeProject(string words, IReadOnlyList<Choice> projects, Choice? current, CancellationToken ct)
    {
        _choices = projects;
        var picked = Pick(words, projects, Page()) ?? (current is not null && Is(words, @"\b(this|that|same|current) (one|project)\b") ? current : null);
        if (picked is null)
            return Unclear(words, AskProject);
        return await On(picked, $"{picked.Said}.", ct);
    }

    // the project is chosen: a question with nothing to pick from is found now, before the caller has told the whole problem
    private async Task<string> On(Choice project, string said, CancellationToken ct)
    {
        foreach (var step in Realm.Project!.Steps)
            if ((await issues.ChoicesAsync(realm, step, project.Id, tag, ct)).Count == 0)
            {
                Reset();
                return Nothing(step, project);
            }
        (_project, _at, _choices, _shown, _misses) = (project, At.Description, [], 0, 0);
        // the project was changed at the read back: what is wrong is already known
        return _description.Length > 0 ? await NextStep(ct) : $"{said} {AskWhat}";
    }

    private string Nothing(IssueStep step, Choice project) => $"I can't create it: {step.None.Replace("{project}", project.Said)}. {Else}";

    private async Task<string> TakeDescription(string words, CancellationToken ct)
    {
        if (words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            return Missed("Tell me a little more about what is wrong.");
        var said = passcode.Length > 0 ? words.Replace(passcode, "[passcode]") : words;
        _description = said.Length > 2000 ? said[..2000] : said;
        _safety |= Is(said, Safety);
        _misses = 0;
        if (app)
        {
            // said again at the read back: the level is already known
            _at = _level.Length > 0 ? At.Confirm : At.Level;
            return Question();
        }
        return await NextStep(ct);
    }

    // the next of the file's questions that still has something to pick from, then the read back
    private async Task<string> NextStep(CancellationToken ct)
    {
        var steps = Realm.Project!.Steps;
        if (_picks.Count < steps.Count)
        {
            var step = steps[_picks.Count];
            _choices = await issues.ChoicesAsync(realm, step, _project!.Id, tag, ct);
            _shown = 0;
            _misses = 0;
            if (_choices.Count == 0)
            {
                var on = _project;
                Reset();
                return Nothing(step, on);
            }
            _at = At.Step;
            return step.Ask;
        }
        _at = At.Confirm;
        return Question();
    }

    private async Task<string> TakeStep(string words, CancellationToken ct)
    {
        var at = Current;
        var step = Realm.Project!.Steps[at];
        var picked = Pick(words, _choices, Page())
            ?? (at > 0 && Is(words, @"\bsame\b") ? _choices.FirstOrDefault(c => c.Id == _picks[at - 1].Pick.Id) : null);
        if (picked is null)
            return Unclear(words, step.Ask);
        if (_redo is null)
            _picks.Add((step, picked));
        else
            (_picks[at], _redo) = ((step, picked), null);
        return await NextStep(ct);
    }

    private string TakeLevel(string words)
    {
        var level = Regex.Match(words, @"\b(low|medium|med|high|urgent|critical)\b", RegexOptions.IgnoreCase);
        if (!level.Success)
            return Missed(AskLevel);
        _level = level.Value.ToLowerInvariant() switch { "low" => "low", "medium" or "med" => "medium", _ => "high" };
        _at = At.Confirm;
        return Question();
    }

    private async Task<string> Confirm(string words, string userId, IReadOnlyList<Choice> projects, CancellationToken ct)
    {
        var right = Is(words, Right);
        var changing = !right && Is(words, Changing);
        if (changing || !right && !Is(words, YesWords))
        {
            if (await Change(words, projects, ct) is { } changed)
                return changed;
            if (!changing)
                return Missed($"Please say yes or no. {Question()}");
            var parts = app ? "what is wrong, or the level" : $"what is wrong, {string.Join(", ", Realm.Project!.Steps.Select(s => s.ReadBack))}, or the project";
            return Missed($"What should I change: {parts}? Or say cancel.");
        }
        var (level, description, project, safety, picks) = (_level, _description, _project, _safety, _picks.ToList());
        Reset();
        if (app)
        {
            if (await issues.QueueSupportAsync(realm, userId, callSid, level, description, tag, ct) is not { } reference)
                return $"Sorry, I couldn't send it just now. {Else}";
            // one digit at a time, so that it can be written down
            _given = reference == 0 ? "" : $"Your reference number is {string.Join(", ", reference.ToString().ToCharArray())}.";
            return $"Done. I've saved your report and I'm passing it to the support team. {(_given.Length > 0 ? _given + " " : "")}{await Mailed(userId, ct)}{Else}";
        }
        if (!await issues.AllowedAsync(realm, userId, tag, ct))
            return $"Your account can't add project issues. {Else}";
        if (await issues.CreateAsync(realm, userId, callSid, project!, description, safety, picks, tag, ct) is not { } number)
            return $"Sorry, I couldn't create the issue. {Else}";
        _given = number == 0 ? "" : $"It's issue number {number} on {project!.Said}.";
        var done = number == 0 ? $"The issue is created on {project!.Said}." : _given;
        return $"Done. {done} {await Mailed(userId, ct)}{Else}";
    }

    // said only when a confirmation really is going to the caller
    private async Task<string> Mailed(string userId, CancellationToken ct) =>
        await issues.CallerDomainAsync(realm, userId, tag, ct) is { } domain ? $"I'll email the details to your address ending in {domain}. " : "";

    // a correction at the read back; null when the words name nothing to change
    private async Task<string?> Change(string words, IReadOnlyList<Choice> projects, CancellationToken ct)
    {
        var said = Regex.Match(words, @"\b(description|details?) (to|is|should be|should say) (?<new>.{8,})$", RegexOptions.IgnoreCase);
        if (said.Success)
        {
            var text = said.Groups["new"].Value;
            _description = passcode.Length > 0 ? text.Replace(passcode, "[passcode]") : text;
            return Question();
        }
        if (Is(words, @"\b(description|details?|wording|what (i said|is wrong)|what's wrong)\b"))
        {
            _at = At.Description;
            return "Okay, tell me again what is wrong.";
        }
        if (app)
        {
            if (Is(words, @"\b(low|medium|med|high|urgent|critical)\b"))
                return TakeLevel(words);
            if (!Is(words, @"\b(level|serious|priority)\b"))
                return null;
            _at = At.Level;
            return AskLevel;
        }
        var steps = Realm.Project!.Steps;
        for (var i = 0; i < steps.Count; i++)
        {
            // "assigned to" is also asked for as "assign it to"
            var word = Regex.Replace(steps[i].ReadBack.Split(' ')[0], "ed$", "");
            if (!Is(words, $@"\b{Regex.Escape(word)}"))
                continue;
            _choices = await issues.ChoicesAsync(realm, steps[i], _project!.Id, tag, ct);
            _shown = 0;
            if (Pick(words, _choices, []) is { } pick)
            {
                _picks[i] = (steps[i], pick);
                return Question();
            }
            (_redo, _at) = (i, At.Step);
            return steps[i].Ask;
        }
        if (Is(words, @"\bsafety\b"))
        {
            _safety = !Is(words, @"\bnot\b|\bremove\b|n't\b");
            return Question();
        }
        var named = Pick(words, projects, []);
        if (named is not null && named.Id == _project!.Id || named is null && !Is(words, @"\b(project|site)\b"))
            return null;
        _picks.Clear();
        if (named is not null)
        {
            return await On(named, "", ct);
        }
        (_project, _at, _choices, _shown) = (null, At.Project, projects, 0);
        return AskProject;
    }

    // the question the caller is on
    private string Question() => _at switch
    {
        At.Project => AskProject,
        At.Description => AskWhat,
        At.Step => Realm.Project!.Steps[Current].Ask,
        At.Level => AskLevel,
        At.Confirm when app => $"I heard: {Quoted()} Level: {_level}. Is that right?",
        _ => $"A new issue on {_project!.Said}: {Quoted()} " +
             $"{string.Join(", ", _picks.Select(p => $"{p.Step.ReadBack} {p.Pick.Said}"))}{(_safety ? ", marked as a safety issue" : "")}. Shall I create it?",
    };

    private string Quoted() => "\"" + _description.TrimEnd('.', ' ', '?', '!') + ".\"";

    private string Missed(string again)
    {
        if (++_misses < MaxMisses)
            return again;
        Reset();
        return $"Let's leave that for now; nothing was saved. {Else}";
    }

    // ---- picking by name ----

    private IReadOnlyList<Choice> Page() => _choices.Take(_shown).Skip(Math.Max(0, _shown - PageSize)).ToList();

    // not a name: read the names, five at a time
    private string Unclear(string words, string question)
    {
        var asked = Is(words, @"\b(list|read|options|choices|which ones|what are|who|more|next)\b");
        if (!asked && ++_misses >= MaxMisses)
        {
            Reset();
            return $"Let's leave that for now; nothing was saved. {Else}";
        }
        if (_shown >= _choices.Count)
            _shown = 0;
        var page = _choices.Skip(_shown).Take(PageSize).Select(c => c.Said).ToList();
        _shown += page.Count;
        var names = page.Count > 1 ? $"{string.Join(", ", page[..^1])} or {page[^1]}" : page[0];
        return $"{(asked ? "" : "I didn't get that. ")}You can pick {names}.{(_shown < _choices.Count ? " Say more to hear others." : "")} {question}";
    }

    private static readonly HashSet<string> Small = new(StringComparer.Ordinal) { "the", "and", "for", "inc", "llc", "ltd", "group", "services", "project", "one" };

    private static List<string> Words(string text) => Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]+").Select(m => m.Value).ToList();

    // two words of a name run together, as they are often heard: "River Bend" said as "riverbend"
    private static IEnumerable<string> Joined(string name)
    {
        var words = Words(name);
        return words.Zip(words.Skip(1), string.Concat).Where(w => w.Length >= 6);
    }

    // the one choice these words name: its whole name, else the only one that shares a word of it; "the second one" counts from what was just read
    public static Choice? Pick(string words, IReadOnlyList<Choice> choices, IReadOnlyList<Choice> page)
    {
        var said = Words(words);
        var spaced = " " + string.Join(" ", said) + " ";
        var joined = string.Concat(said);
        var whole = choices
            .SelectMany(c => new[] { c.Said, c.Stored }.Select(n => (c, name: Words(n))))
            .Where(x => x.name.Count > 0 && (spaced.Contains(" " + string.Join(" ", x.name) + " ") || string.Concat(x.name) is { Length: >= 5 } run && joined.Contains(run)))
            .OrderByDescending(x => string.Concat(x.name).Length).Select(x => x.c).FirstOrDefault();
        if (whole is not null)
            return whole;
        var shared = choices
            .Select(c => (c, n: Words(c.Said).Concat(Words(c.Stored)).Distinct().Count(w => w.Length >= 3 && !Small.Contains(w) && said.Contains(w))
                + (Joined(c.Said).Concat(Joined(c.Stored)).Any(said.Contains) ? 1 : 0)))
            .Where(x => x.n > 0).OrderByDescending(x => x.n).ToList();
        if (shared.Count > 0)
            return shared.Count == 1 || shared[0].n > shared[1].n ? shared[0].c : null;
        var ordinal = Array.FindIndex(["first", "second", "third", "fourth", "fifth"], o => said.Contains(o));
        return ordinal >= 0 && ordinal < page.Count ? page[ordinal] : null;
    }
}
