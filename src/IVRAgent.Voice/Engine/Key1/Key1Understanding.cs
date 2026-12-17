using System.Text.Json;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine.Key1;

// What the caller asked, as the code uses it. The model never answers and never chooses a lookup.
public sealed record Ask(
    string Want = "other",     // count, list, detail, overview, start_date, ranking, change, price, message, bye, other
    string About = "none",     // projects, equipment, assets, tests, issues, none (= what was last talked about)
    string Project = "",       // the project named in THIS message
    bool AllProjects = false,  // the caller said all / in total / across
    string Type = "",          // a kind of equipment or asset, "battery system"
    string State = "",         // started, no_level, signed, failed, closed, pending, with_assets, without_assets
    int Level = 0,
    bool ByLevel = false,
    int Month = 0,             // 1-12: "added in October"
    int Pick = 0,              // "the second one" = 2; read by code, never by the model
    string By = "",            // split the figure: project, category, month, level, kind, equipment, failed
    string Unsupported = "",   // a condition nothing here can hold, "completed", "location": said back, never dropped
    string Item = "",          // one particular piece, by its tag or name: "ATS23"
    Period? When = null,       // "last week", "in 2025"; read by code, never by the model
    bool Newest = false,       // "the newest", "the latest ones"; read by code
    string Kind = "");         // "equipment" or "asset": only those tests; read by code

public static class Key1Understanding
{
    private const string Prompt =
        """
        You read one thing a caller said on a phone line about their construction projects, and report what they asked by calling the function.
        Never answer. Report only what their LAST message asks. The earlier message and reply are only for working out what "it", "them" or "those" mean.
        intent: count (how many, is there any, what was added), list (show them, which ones, what are they), overview (tell me about a project or my projects,
        or what its status is),
        start_date (when a project started), ranking (which is ahead, behind, best, biggest, most), change (asks YOU to change, add, delete or book),
        price, message (wants to leave a message for the team, or to be called back), bye (finished), chat (greeting, small talk, anything else).
        about: equipment (also "pieces", "machines"), assets, tests, issues, projects (which or how many projects they have), same_as_before when the
        message names none of these.
        project: the project named in the last message, written as in the caller's list below even if misheard; "all" only if they say all, total,
        overall or across; otherwise empty.
        category: the kind of equipment or asset they name, in the words of the category lists below ("UPS" stays "UPS"). Always fill it when they
        name a kind, even one that is not in the lists, such as "pumps"; otherwise empty. A kind from the asset list means about is assets.
        A make or a model they name ("Vertiv", "WLM070A") goes in category too.
        item: the tag or own name of ONE particular piece of equipment they ask about, such as "ATS23" or "CRAC 01", without other words. A kind in
        general ("pumps", "battery systems") goes in category, and item stays empty.
        filter: started; not_started (not started, haven't started, no level yet); level_1, level_2, level_3; signed; failed; open, closed or pending
        (issues); has_assets or no_assets (equipment that has, or does not have, assets); otherwise empty.
        month: 1 to 12 if they name one month; otherwise 0.
        split_by: only when they want the figure in groups: project (each project), category (also "how many kinds" or types), month (also what was added
        in two or more months), level, test_type (equipment tests against asset tests), equipment (which equipment has the issues); otherwise empty.
        cant: ONLY a condition that none of the fields above can hold, such as by location, building or hall, completed or finished (not recorded; it
        is NOT closed), assigned to a person, or slang like "gathering dust". Never guess a filter for such words.
        Dates and periods (today, last week, last month, a year) are read separately: they never go here.
        A project, a category or a status listed above never goes here. Otherwise empty.
        """;

    private static readonly ToolDefinition Tool = new("ask", "What the caller asked.",
        """
        {"type":"object","additionalProperties":false,
         "required":["intent","about","project","category","item","filter","month","split_by","cant"],
         "properties":{
           "intent":{"type":"string","enum":["count","list","overview","start_date","ranking","change","price","message","bye","chat"]},
           "about":{"type":"string","enum":["equipment","assets","tests","issues","projects","same_as_before"]},
           "project":{"type":"string"},"category":{"type":"string"},"item":{"type":"string"},
           "filter":{"type":"string","enum":["","started","not_started","level_1","level_2","level_3","signed","failed","open","closed","pending","has_assets","no_assets"]},
           "month":{"type":"integer"},
           "split_by":{"type":"string","enum":["","project","category","month","level","test_type","equipment"]},
           "cant":{"type":"string"}}}
        """, Strict: true);

    // names: the caller's own projects and categories, so the model picks a real one instead of guessing at what it heard
    public static EngineRequest Request(string names, string words, string askedBefore, string agentSaidLast)
    {
        List<ChatMessage> messages = [ChatMessage.System($"{Prompt}\n{names}")];
        if (askedBefore.Length > 0)
            messages.Add(ChatMessage.User(askedBefore));
        messages.AddRange([ChatMessage.Assistant(agentSaidLast), ChatMessage.User(words)]);
        return new(messages, [Tool], Tool.Name);
    }

    public static async Task<Ask> ReadAsync(IChatStreamer model, string names, string words, string askedBefore, string agentSaidLast, string tag, CancellationToken ct)
    {
        var request = Request(names, words, askedBefore, agentSaidLast);
        await foreach (var delta in model.StreamAsync(request.Messages, request.Tools, tag, ct, request.ForceTool))
            if (delta is ToolCallsDelta { Calls.Count: > 0 } made)
                return Parse(made.Calls[0].ArgumentsJson);
        return new Ask();
    }

    private sealed record Form(string? Intent, string? About, string? Project, string? Category, string? Item, string? Filter, int Month, string? SplitBy,
        string? Cant);

    public static Ask Parse(string json)
    {
        var f = JsonSerializer.Deserialize<Form>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        if (f is null)
            return new Ask();
        var filter = f.Filter ?? "";
        var split = f.SplitBy ?? "";
        var project = f.Project?.Trim() ?? "";
        if (project == "same_as_before")   // the word for "about", put in the wrong field
            project = "";
        var all = project.Equals("all", StringComparison.OrdinalIgnoreCase);
        var level = filter.StartsWith("level_", StringComparison.Ordinal) ? int.Parse(filter[6..]) : 0;
        var ask = new Ask(
            Want: f.Intent is null or "chat" ? "other" : f.Intent,
            About: f.About is null or "same_as_before" ? "none" : f.About,
            Project: all ? "" : project,
            AllProjects: all,
            Type: f.Category?.Trim() ?? "",
            State: filter switch { "not_started" => "no_level", "has_assets" => "with_assets", "no_assets" => "without_assets", _ => level > 0 ? "" : filter },
            Level: level,
            ByLevel: split == "level",
            Month: f.Month,
            By: split == "test_type" ? "kind" : split,
            Unsupported: f.Cant?.Trim() ?? "",
            Item: f.Item?.Trim() ?? "");

        // a kind put in the wrong field: "how many battery systems" names no particular piece
        if (ask.Item.Length > 0 && !ask.Item.Any(char.IsAsciiDigit) && ask.Want is "count" or "list")
            ask = ask with { Type = ask.Type.Length > 0 ? ask.Type : ask.Item, Item = "" };

        // some filters and splits only make sense for one subject, whatever "about" says
        if (filter is "started" or "not_started" or "has_assets" or "no_assets")
            ask = ask with { About = "equipment" };
        if (filter is "open" or "closed" or "pending" || split == "equipment")
            ask = ask with { About = "issues" };
        if (filter is "signed" or "failed")
            ask = ask with { About = "tests", By = filter == "failed" ? "failed" : ask.By };
        // a question that names a project is about that project, not about the list of projects
        if (ask.Project.Length > 0 && ask.About == "projects")
            ask = ask with { About = ask.Type.Length > 0 ? "equipment" : "none" };
        return ask;
    }

    // the one table of what each subject can be narrowed and split by; anything else is said to be impossible, never dropped
    private static readonly Dictionary<string, (string[] States, string[] Splits, bool Level, bool Type, bool Month)> Can = new()
    {
        ["equipment"] = (["", "started", "no_level", "with_assets", "without_assets"], ["", "project", "category", "month", "level"], true, true, true),
        ["assets"]    = ([""], ["", "project", "category", "month"], false, true, true),
        ["tests"]     = (["", "signed", "failed"], ["", "project", "kind", "level", "failed"], true, false, false),
        ["issues"]    = (["", "open", "closed", "pending"], ["", "project", "equipment"], false, false, true),
    };

    public static bool CanAnswer(Ask ask) =>
        Can.TryGetValue(ask.About, out var can)
        && can.States.Contains(ask.State)
        && can.Splits.Contains(ask.By.Length > 0 ? ask.By : ask.ByLevel ? "level" : "")
        && (ask.Level == 0 || can.Level)
        && (ask.Type.Length == 0 || can.Type)
        && (ask.Month == 0 && ask.When is null || can.Month);
}
