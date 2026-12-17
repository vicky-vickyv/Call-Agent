using System.Text;
using IVRAgent.Voice.Knowledge;

namespace IVRAgent.Voice.Policy;

// The system prompt as data: sections of lines, each shown only when its conditions hold, with {placeholders} filled from the flow and the
// call, and a few lines that the code fills with what only it knows (the flow's knowledge, its details, its hand-offs ...).
//
//   { "title": "WHAT YOU CAN DO (only this):", "when": ["structured"], "lines": [
//       { "text": "- Take a REQUEST ({label}): collect the details below[{readBack}].", "when": ["hasFields"] },
//       { "insert": "handoffs" } ] }
//
//   when    every named condition must hold; "!name" means it must NOT. See Conditions.
//   text    a line; {value} and [ optional {value} parts ] as in TextTemplate. See Values.
//   insert  lines the code supplies, see Inserts
public sealed class PromptPolicy
{
    // The conditions a "when" may name: what is true about the flow and the call right now
    public static readonly IReadOnlyList<string> Conditions =
        ["structured", "tools", "hasFields", "confirmBefore", "hasHandoffs", "hasLookups", "hasVerifying", "hasRemembered", "hasKnown", "hasLookedUp", "hasHeld", "hasMenu", "takesMessages", "hasNotShown", "canVerify", "hasSlot"];

    // The {values} a line may use
    public static readonly IReadOnlyList<string> Values =
        ["persona", "role", "organization", "label", "labelUpper", "readBack", "handoffs", "remembered", "known", "lookedUp", "held", "heldValue", "notShown", "keypad"];

    // The lines the code supplies
    public static readonly IReadOnlyList<string> Inserts =
        ["can", "cannot", "queries", "knowledge", "fields", "rules", "state", "menu"];

    public List<PromptSection> Sections { get; set; } = [];

    // How the code's own lists are written: one line per item
    //   handoffItem {to} {when}     fieldLine {name} {label} {required} {describe} {hint}     queryLine {name} {describe}
    //   itemLine {text} (a capability or a rule)     rememberedItem {key} {value} (also used for what the caller's number told)
    //   menuItem {key} {label}     menuRepeatItem {key}
    //   readBack, requiredWord, optionalWord, stateEmpty: words the code puts into the values above
    public Dictionary<string, string> Formats { get; set; } = new();

    public static readonly IReadOnlyList<string> RequiredFormats =
        ["handoffItem", "fieldLine", "queryLine", "itemLine", "rememberedItem", "readBack", "requiredWord", "optionalWord", "stateEmpty", "menuItem", "menuRepeatItem"];

    public List<string> Problems()
    {
        var problems = new List<string>();
        if (Sections.Count == 0)
            problems.Add("prompt.sections is empty: the model would get no instructions");
        foreach (var key in RequiredFormats.Where(k => !Formats.TryGetValue(k, out var f) || string.IsNullOrWhiteSpace(f)))
            problems.Add($"prompt.formats.{key} is missing");
        for (var i = 0; i < Sections.Count; i++)
        {
            var at = $"prompt.sections[{i}]{(string.IsNullOrWhiteSpace(Sections[i].Title) ? "" : $" ({Sections[i].Title})")}";
            CheckConditions(Sections[i].When, at, problems);
            foreach (var line in Sections[i].Lines)
            {
                CheckConditions(line.When, at, problems);
                if (line.Insert is { Length: > 0 } insert && !Inserts.Contains(insert))
                    problems.Add($"{at}: \"{insert}\" is not a known insert (known: {string.Join(", ", Inserts)})");
                if (line.Text is null == (line.Insert is null))
                    problems.Add($"{at}: a line needs exactly one of \"text\" and \"insert\"");
                foreach (var name in TextTemplate.Columns(line.Text ?? ""))
                    if (!Values.Contains(name, StringComparer.OrdinalIgnoreCase))
                        problems.Add($"{at}: {{{name}}} is not a known value (known: {string.Join(", ", Values)})");
            }
        }
        return problems;
    }

    public static void CheckConditions(IReadOnlyList<string> when, string at, List<string> problems)
    {
        foreach (var condition in when.Select(c => c.TrimStart('!')).Where(c => !Conditions.Contains(c)))
            problems.Add($"{at}: \"{condition}\" is not a known condition (known: {string.Join(", ", Conditions)})");
    }

    // The prompt for one reply. state: the condition names that hold; values: the {values}; inserts: the lines the code supplies.
    public string Render(ISet<string> state, IReadOnlyDictionary<string, string?> values, IReadOnlyDictionary<string, IReadOnlyList<string>> inserts)
    {
        var prompt = new StringBuilder();
        foreach (var section in Sections)
        {
            if (!Holds(section.When, state))
                continue;
            var lines = new List<string>();
            foreach (var line in section.Lines)
            {
                if (!Holds(line.When, state))
                    continue;
                if (line.Insert is { } insert)
                    lines.AddRange(inserts.TryGetValue(insert, out var supplied) ? supplied : []);
                else if (TextTemplate.Render(line.Text!, values) is { Length: > 0 } text)
                    lines.Add(text);
            }
            if (lines.Count == 0)
                continue;   // a section whose lines are all switched off (or empty) is left out, title and all
            if (!string.IsNullOrWhiteSpace(section.Title))
                prompt.AppendLine(TextTemplate.Render(section.Title, values));
            foreach (var line in lines)
                prompt.AppendLine(line);
            if (section.Blank)
                prompt.AppendLine();
        }
        return prompt.ToString().TrimEnd();
    }

    // every named condition holds ("!name": must not hold); also for a flow's rule sets
    public static bool Holds(IReadOnlyList<string> when, ISet<string> state) =>
        when.All(c => c.StartsWith('!') ? !state.Contains(c[1..]) : state.Contains(c));
}

public sealed class PromptSection
{
    public string? Title { get; set; }
    public List<string> When { get; set; } = [];
    public List<PromptLine> Lines { get; set; } = [];

    // An empty line after the section
    public bool Blank { get; set; } = true;
}

public sealed class PromptLine
{
    public string? Text { get; set; }
    public string? Insert { get; set; }
    public List<string> When { get; set; } = [];
}
