namespace IVRAgent.Voice.Engine.Key1;

// What to ask next, decided and worded here, with no model call. The question follows the scope: which project (or all
// of them) and what was just answered. Nothing already asked or answered for that project is asked again.
public sealed class Key1FollowUps
{
    // Question: what the caller hears. Meaning and Ask: what a "yes" does.
    public sealed record Offer(string Topic, Project? Project, string Question, string Meaning, Ask Ask);

    // after an answer about <key>, these come next, best first
    private static readonly Dictionary<string, string[]> After = new()
    {
        ["projects"]        = ["project", "issues", "tests", "count:assets"],
        ["overview"]        = ["list:equipment", "issues", "bylevel", "list:assets", "start"],
        ["count:equipment"] = ["list:equipment", "started", "nolevel", "count:assets"],
        ["started"]         = ["level1", "nolevel", "list:equipment", "tests"],
        ["nolevel"]         = ["started", "list:equipment", "tests"],
        ["level1"]          = ["nolevel", "bylevel", "list:equipment"],
        ["list:equipment"]  = ["started", "tests", "count:assets"],
        ["item"]            = ["issues", "bylevel", "list:assets"],
        ["count:assets"]    = ["list:assets", "tests", "list:equipment"],
        ["list:assets"]     = ["tests", "list:equipment", "issues"],
        ["tests"]           = ["bylevel", "signed", "issues"],
        ["bylevel"]         = ["signed", "issues", "list:equipment"],
        ["signed"]          = ["bylevel", "issues", "list:assets"],
        ["failed"]          = ["issues", "bylevel"],
        ["issues"]          = [],   // the project the issue is on (WithIssue), else another project
        ["start"]           = ["list:equipment", "tests", "issues"],
    };

    // several ways to ask each one, taken in turn so the caller does not keep hearing the same opening. No names in them.
    private static readonly Dictionary<string, string[]> Wordings = new()
    {
        ["list:equipment"] =
        [
            "Shall I list some of the equipment?",
            "Want to hear a few of the equipment names?",
            "I can read out some of the equipment, would that help?",
            "Should we go through some of the equipment?",
            "How about I name a few pieces for you?",
        ],
        ["started"] =
        [
            "Do you want to know how many have started?",
            "Shall I check how much of it is under way?",
            "Want the number that have already started?",
            "Should I tell you how far the equipment has got?",
        ],
        ["nolevel"] =
        [
            "Shall I tell you how many still have no level?",
            "Do you want to know how many are yet to get a level?",
            "Want to see what's still waiting for a level?",
            "Should I check how many haven't been given a level yet?",
        ],
        ["level1"] =
        [
            "Do you want to know how many are at Level 1?",
            "Shall I check how many have reached Level 1?",
            "Want the Level 1 count?",
            "Should I tell you how many are sitting at Level 1?",
        ],
        ["count:assets"] =
        [
            "Do you want to know how many assets there are?",
            "Shall I check the asset count?",
            "Want to hear about the assets as well?",
            "Should we look at the assets next?",
        ],
        ["list:assets"] =
        [
            "Would you like to hear some of the assets?",
            "Shall I read out a few of the assets?",
            "Want me to name some of them?",
            "How about a few examples of the assets?",
        ],
        ["tests"] =
        [
            "Do you want to know how many tests there are?",
            "Shall we look at the tests next?",
            "Want the test numbers too?",
            "Should I check on the testing?",
        ],
        ["bylevel"] =
        [
            "Do you want the tests broken down by level?",
            "Shall I split the tests by level for you?",
            "Want to see how the tests spread across the levels?",
            "Should I go through the tests level by level?",
        ],
        ["signed"] =
        [
            "Do you want to know how many tests are signed?",
            "Shall I check whether any have been signed off?",
            "Want to hear how the sign-offs stand?",
            "Should I tell you how many are signed so far?",
        ],
        ["issues"] =
        [
            "Would you like to hear about the open issues?",
            "Shall I check for anything still open?",
            "Want me to run through the open issues?",
            "Is it worth looking at what's still unresolved?",
        ],
        ["start"] =
        [
            "Do you want to know when it started?",
            "Shall I tell you the start date?",
            "Want to know when work began?",
        ],
        ["those"] =         // after a count of one kind or one month
        [
            "Shall I read some of those out?",
            "Want to hear a few of them?",
            "Should I name some of those?",
        ],
        ["issue project"] = // after an open issue was read out
        [
            "Shall I tell you more about that project?",
            "Want an overview of that project?",
            "Would you like a summary of that project?",
        ],
        ["project"] =       // all projects in scope: go into one
        [
            "Would you like to go through one of your projects?",
            "Shall I give you a summary of one of them?",
            "Want to start with one project?",
        ],
        ["other project"] = // one project in scope: move on
        [
            "Would you like to look at another project?",
            "Shall we move on to another project?",
            "Want a summary of a different one?",
        ],
    };

    private readonly HashSet<string> _done = [];
    private int _turn;
    private bool _offeredProject;

    public void Covered(Project? project, string topic)
    {
        // an overview has already said these figures
        string[] topics = topic == "overview" ? ["overview", "started", "nolevel", "count:equipment", "count:assets", "tests", "signed"] : [topic];
        foreach (var t in topics)
            _done.Add(Key(project, t));
    }

    // "how many were added in October?" is followed by reading those out, not by another subject
    public Offer? Those(Project? inHand, Ask list)
    {
        if (!_done.Add(Key(inHand, $"those/{list.About}/{list.Type}/{list.Month}/{list.When?.Said}")))
            return null;
        _offeredProject = false;
        return new Offer("those", inHand, Say("those"), "List them.", list);
    }

    // an open issue was read out: more about the project it is on, unless that was already given
    public Offer? WithIssue(Project on)
    {
        if (!_done.Add(Key(on, "overview")))
            return null;
        _offeredProject = true;
        return new Offer("overview", on, Say("issue project"), $"Tell me about {on.Name}.", new Ask("overview"));
    }

    // the next thing to ask: what follows from the last answer in this scope, else moving to a project not yet talked about
    public Offer? Next(Project? inHand, string after, IReadOnlyList<Project> projects)
    {
        var offer = After.GetValueOrDefault(after, [])
            .Select(t => t == "project" ? IntoProject(null, projects)
                : !_done.Contains(Key(inHand, t)) && Has(t, inHand, projects) ? Make(t, inHand) : null)
            .FirstOrDefault(o => o is not null);
        offer ??= IntoProject(inHand, projects);
        _offeredProject = offer?.Topic == "overview";
        if (offer is not null)
            Covered(offer.Project, offer.Topic == "overview" ? "offered" : offer.Topic);
        if (offer?.Topic == "overview")
            _done.Add(Key(offer.Project, "overview"));
        return offer;
    }

    // a project not yet talked about, never offered twice running
    private Offer? IntoProject(Project? inHand, IReadOnlyList<Project> projects) =>
        !_offeredProject && projects.FirstOrDefault(p => p != inHand && !_done.Contains(Key(p, "overview"))) is { } other
            ? new Offer("overview", other, Say(inHand is null ? "project" : "other project"), $"Tell me about {other.Name}.", new Ask("overview"))
            : null;

    private static string Key(Project? p, string topic) => $"{p?.Id ?? "all"}/{topic}";

    // nothing is offered that the scope does not have
    private static bool Has(string topic, Project? p, IReadOnlyList<Project> projects)
    {
        IReadOnlyList<Project> scope = p is null ? projects : [p];
        return topic switch
        {
            "list:equipment" or "count:equipment" => scope.Sum(x => x.Equipment) > 0,
            "started" or "level1" => scope.Sum(x => x.WithLevel) > 0,
            "nolevel" => scope.Sum(x => x.Equipment - x.WithLevel) > 0,
            "count:assets" or "list:assets" => scope.Sum(x => x.Assets) > 0,
            "tests" or "bylevel" or "signed" => scope.Sum(x => x.Tests) > 0,
            "issues" => scope.Sum(x => x.OpenIssues) > 0,
            "start" => p?.Started is not null,
            _ => false,
        };
    }

    private Offer Make(string topic, Project? p)
    {
        var (meaning, ask) = topic switch
        {
            "list:equipment" => ("List the equipment.", new Ask("list", "equipment")),
            "started" => ("How many pieces of equipment have started?", new Ask("count", "equipment", State: "started")),
            "nolevel" => ("How many have no level yet?", new Ask("count", "equipment", State: "no_level")),
            "level1" => ("How many are at Level 1?", new Ask("count", "equipment", Level: 1)),
            "count:assets" => ("How many assets are there?", new Ask("count", "assets")),
            "list:assets" => ("List the assets.", new Ask("list", "assets")),
            "tests" => ("How many tests are there?", new Ask("count", "tests")),
            "bylevel" => ("How many tests are at each level?", new Ask("count", "tests", ByLevel: true)),
            "signed" => ("How many tests are signed?", new Ask("count", "tests", State: "signed")),
            "issues" => ("What are the open issues?", new Ask("count", "issues", State: "open")),
            _ => ("When did it start?", new Ask("start_date")),
        };
        return new Offer(topic, p, Say(topic), meaning, ask);
    }

    private string Say(string topic) => Wordings[topic][_turn++ % Wordings[topic].Length];
}
