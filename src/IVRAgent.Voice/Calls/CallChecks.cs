using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Calls;

// Exact checks of a finished call, found by code from the call's record alone (the lines said, the tools used, the saved details, the numbers measured from the audio and the
// second transcript). They know no business, no flow, no language and no tool by name: every setting is data in Data/post-call.json ("codeChecks": the thresholds, which tools
// play which role, the sentence marks, the severities), and a flow can change them under flows.<name>.codeChecks. A check that cannot run on a call (an older record with no tool
// arguments, a call with no recording) says why and is listed as skipped; it never invents a finding. The checks only add findings: they never change what the model said.

// One check as configured: whether it runs, how serious a finding is, the issue Kind its rows get, whether it needs a person, and its own numbers and severities
public sealed record CheckConfig(bool On, string Severity, string Kind, bool NeedsHuman, IReadOnlyDictionary<string, double> Numbers, IReadOnlyDictionary<string, string> Severities)
{
    public double N(string key) => Numbers[key];
    public string Sev(string key) => Severities.TryGetValue(key, out var s) ? s : Severity;
}

// What a check is allowed to be given and the values it gets when the file says nothing: (key, smallest, largest, default) for a number, (key, default) for a severity
internal sealed record CheckSpec(string Severity, string Kind, bool NeedsHuman, (string Key, double Min, double Max, double Default)[] Numbers, (string Key, string Default)[] Severities);

public sealed class CodeCheckSettings
{
    public static readonly IReadOnlyList<string> SeverityNames = ["info", "low", "medium", "high"];
    public static readonly IReadOnlyList<string> RoleNames = ["free_text", "confirm", "hang_up", "commit"];

    internal static readonly IReadOnlyDictionary<string, CheckSpec> Specs = new Dictionary<string, CheckSpec>
    {
        ["repeat_sentence"] = new("medium", "code_check", false, [("minWords", 2, 20, 4), ("similarity", 0.5, 1, 0.85), ("loopAt", 2, 10, 3), ("minShare", 0.1, 1, 0.5)], [("loopSeverity", "high"), ("againSeverity", "low")]),
        ["stacked_questions"] = new("low", "code_check", false, [], [("afterConfirmSeverity", "medium")]),
        ["ungrounded_save"] = new("high", "code_check", true, [("minNewWords", 1, 10, 1)], []),
        ["heard_differently"] = new("info", "recognition_flag", false, [("minDifference", 0, 1, 0.1), ("minChars", 1, 50, 3), ("toleranceSeconds", 0, 10, 1.5)], []),
        ["long_silence"] = new("medium", "code_check", false, [("seconds", 3, 120, 6), ("most", 1, 10, 3)], []),
        ["slow_replies"] = new("low", "code_check", false, [("medianSeconds", 1, 60, 3), ("longestSeconds", 2, 120, 10)], []),
        ["talk_over"] = new("low", "code_check", false, [("count", 1, 50, 2)], []),
        ["call_lingered"] = new("medium", "code_check", false, [("seconds", 2, 120, 8)], []),
    };

    public static IEnumerable<string> CheckNames => Specs.Keys;

    private static readonly string[] TopKeys = ["questionMarks", "sentenceEnds", "ignoreNotes", "toolRoles", "toolSuccess", "scoreCaps", "checks"];
    private static readonly Regex PlainKind = new("^[a-z][a-z_]{0,19}$", RegexOptions.Compiled);
    private static readonly Regex ToolName = new("^[A-Za-z0-9_.-]{1,60}$", RegexOptions.Compiled);

    public string QuestionMarks { get; private init; } = "?¿？؟";
    public string SentenceEnds { get; private init; } = ".!?…。！？؟";
    public IReadOnlyList<string> IgnoreNotes { get; private init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Roles { get; private init; } = new Dictionary<string, IReadOnlyList<string>>();
    public IReadOnlyList<string> SuccessKeys { get; private init; } = [];
    public IReadOnlyList<string> FailureKeys { get; private init; } = [];
    public IReadOnlyDictionary<string, CheckConfig> Checks { get; private init; } = new Dictionary<string, CheckConfig>();
    public IReadOnlyDictionary<string, int> ScoreCaps { get; private init; } = new Dictionary<string, int>();
    private JsonObject Source { get; init; } = new();

    // No checks at all (the file has no codeChecks section)
    public static CodeCheckSettings Off { get; } = new();

    // The highest score the assistant may be given with these findings (the lowest cap of their severities), or null when no cap applies
    public int? CapFor(IEnumerable<CodeFinding> findings)
    {
        var caps = findings.Select(f => ScoreCaps.TryGetValue(f.Severity, out var cap) ? (int?)cap : null).OfType<int>().ToList();
        return caps.Count == 0 ? null : caps.Min();
    }

    public bool IsRole(string tool, string role) => Roles.TryGetValue(role, out var names) && names.Contains(tool, StringComparer.OrdinalIgnoreCase);

    // The settings as the file gives them; a wrong file is refused with the reason (like the rest of the instructions)
    public static CodeCheckSettings Parse(JsonObject? node)
    {
        if (node is null)
            return Off;
        foreach (var key in node.Select(p => p.Key))
            if (!TopKeys.Contains(key))
                throw new FormatException($"codeChecks: \"{key}\" is not a setting ({string.Join(", ", TopKeys)})");

        var roles = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var (role, tools) in node["toolRoles"] as JsonObject ?? [])
        {
            if (!RoleNames.Contains(role))
                throw new FormatException($"codeChecks.toolRoles: \"{role}\" is not a role ({string.Join(", ", RoleNames)})");
            var names = Strings($"codeChecks.toolRoles.{role}", tools);
            if (names.Any(n => !ToolName.IsMatch(n)))
                throw new FormatException($"codeChecks.toolRoles.{role}: a tool name is letters, digits and _ . - only");
            roles[role] = names;
        }

        var success = node["toolSuccess"] as JsonObject ?? [];
        foreach (var key in success.Select(p => p.Key))
            if (key is not ("trueKeys" or "falseKeys"))
                throw new FormatException($"codeChecks.toolSuccess: \"{key}\" is not a setting (trueKeys, falseKeys)");

        var caps = new Dictionary<string, int>();
        foreach (var (severity, cap) in node["scoreCaps"] as JsonObject ?? [])
        {
            if (!SeverityNames.Contains(severity))
                throw new FormatException($"codeChecks.scoreCaps: \"{severity}\" is not one of {string.Join(", ", SeverityNames)}");
            caps[severity] = cap is JsonValue v && v.TryGetValue<int>(out var n) && n is >= 0 and <= 100 ? n : throw new FormatException($"codeChecks.scoreCaps.{severity}: a whole number from 0 to 100");
        }

        var checks = new Dictionary<string, CheckConfig>();
        foreach (var (id, entry) in node["checks"] as JsonObject ?? [])
        {
            if (!Specs.TryGetValue(id, out var spec))
                throw new FormatException($"codeChecks.checks: \"{id}\" is not a check ({string.Join(", ", Specs.Keys)})");
            checks[id] = ParseCheck(id, spec, entry as JsonObject ?? throw new FormatException($"codeChecks.checks.{id}: a check is an object"));
        }

        return new CodeCheckSettings
        {
            QuestionMarks = Text(node["questionMarks"], "codeChecks.questionMarks", "?¿？؟"),
            SentenceEnds = Text(node["sentenceEnds"], "codeChecks.sentenceEnds", ".!?…。！？؟"),
            IgnoreNotes = Strings("codeChecks.ignoreNotes", node["ignoreNotes"]),
            Roles = roles,
            SuccessKeys = Strings("codeChecks.toolSuccess.trueKeys", success["trueKeys"]),
            FailureKeys = Strings("codeChecks.toolSuccess.falseKeys", success["falseKeys"]),
            Checks = checks,
            ScoreCaps = caps,
            Source = (JsonObject)node.DeepClone(),
        };
    }

    // The settings with a flow's own changes laid over them: {"check_name": {"on": false, "similarity": 0.9}}. Anything the check does not know is refused.
    public CodeCheckSettings With(JsonObject? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return this;
        var source = (JsonObject)Source.DeepClone();
        if (source["checks"] is not JsonObject checks)
            source["checks"] = checks = new JsonObject();
        foreach (var (name, change) in overrides)
        {
            if (change is not JsonObject values)
                throw new FormatException($"codeChecks (flow): \"{name}\" is an object of settings");
            if (checks[name] is JsonObject existing)
                foreach (var (key, value) in values)
                    existing[key] = value?.DeepClone();
            else
                checks[name] = values.DeepClone();
        }
        return Parse(source);
    }

    private static CheckConfig ParseCheck(string id, CheckSpec spec, JsonObject entry)
    {
        var where = $"codeChecks.checks.{id}";
        var allowed = new HashSet<string>(["on", "severity", "kind", "needsHuman"]);
        allowed.UnionWith(spec.Numbers.Select(n => n.Key));
        allowed.UnionWith(spec.Severities.Select(s => s.Key));
        foreach (var key in entry.Select(p => p.Key))
            if (!allowed.Contains(key))
                throw new FormatException($"{where}: \"{key}\" is not a setting of this check ({string.Join(", ", allowed)})");

        bool Flag(string key, bool fallback) => entry[key] is null ? fallback : entry[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw new FormatException($"{where}.{key}: true or false");
        string Severity(string key, string fallback)
        {
            var s = entry[key] is null ? fallback : entry[key] is JsonValue v && v.TryGetValue<string>(out var t) ? t : throw new FormatException($"{where}.{key}: a severity");
            return SeverityNames.Contains(s) ? s : throw new FormatException($"{where}.{key}: \"{s}\" is not one of {string.Join(", ", SeverityNames)}");
        }

        var kind = entry["kind"] is null ? spec.Kind : entry["kind"] is JsonValue k && k.TryGetValue<string>(out var kv) ? kv : throw new FormatException($"{where}.kind: a plain name");
        if (!PlainKind.IsMatch(kind))
            throw new FormatException($"{where}.kind: \"{kind}\" is not a plain kind name (lower case letters and _, at most 20)");

        var numbers = new Dictionary<string, double>();
        foreach (var (key, min, max, fallback) in spec.Numbers)
        {
            var value = entry[key] is null ? fallback : entry[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : throw new FormatException($"{where}.{key}: a number");
            if (value < min || value > max)
                throw new FormatException($"{where}.{key}: {value.ToString(CultureInfo.InvariantCulture)} is outside {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}");
            numbers[key] = value;
        }
        var severities = spec.Severities.ToDictionary(s => s.Key, s => Severity(s.Key, s.Default));
        return new CheckConfig(Flag("on", true), Severity("severity", spec.Severity), kind, Flag("needsHuman", spec.NeedsHuman), numbers, severities);
    }

    private static string Text(JsonNode? node, string where, string fallback)
    {
        if (node is null)
            return fallback;
        var s = node is JsonValue v && v.TryGetValue<string>(out var t) ? t : throw new FormatException($"{where}: text");
        return s.Length is > 0 and <= 40 ? s : throw new FormatException($"{where}: 1 to 40 characters");
    }

    private static List<string> Strings(string where, JsonNode? node)
    {
        if (node is null)
            return [];
        if (node is not JsonArray array)
            throw new FormatException($"{where}: a list of text");
        return array.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : throw new FormatException($"{where}: a list of text")).ToList();
    }
}

// One thing the checks found: which check, the issue Kind its row gets, the line it is about (1-based, as the review's transcript is numbered; null: the whole call), how serious,
// a plain sentence, the evidence behind it and whether it needs a person
public sealed record CodeFinding(string Check, string Kind, int? Line, string Severity, string Text, JsonObject Evidence, bool NeedsHuman)
{
    public JsonObject ToJson() => new()
    {
        ["check"] = Check, ["kind"] = Kind, ["line"] = Line, ["severity"] = Severity, ["text"] = Text, ["needsHuman"] = NeedsHuman, ["evidence"] = Evidence.DeepClone(),
    };
}

public sealed record CodeCheckSkip(string Check, string Why);

public sealed record CodeCheckRun(IReadOnlyList<CodeFinding> Findings, IReadOnlyList<string> Ran, IReadOnlyList<CodeCheckSkip> Skipped)
{
    public bool NeedsHuman => Findings.Any(f => f.NeedsHuman);

    public string? Worst => Findings.Count == 0 ? null : CodeCheckSettings.SeverityNames[Findings.Max(f => CodeCheckSettings.SeverityNames.ToList().IndexOf(f.Severity))];

    // What was found, which checks ran and which were skipped and why; with the findings themselves unless asked to leave them out
    public JsonObject ToJson(bool findings = true)
    {
        var json = new JsonObject
        {
            ["found"] = Findings.Count,
            ["ran"] = new JsonArray(Ran.Select(r => (JsonNode?)r).ToArray()),
            ["skipped"] = new JsonArray(Skipped.Select(s => (JsonNode?)new JsonObject { ["check"] = s.Check, ["why"] = s.Why }).ToArray()),
        };
        if (findings)
            json["findings"] = new JsonArray(Findings.Select(f => (JsonNode?)f.ToJson()).ToArray());
        return json;
    }
}

// A save the tools made (its role is "commit"), with the steps that had succeeded before it: what a reviewer needs to see that a time, say, was checked before it was booked
public sealed record CommitSteps(ToolLine Commit, IReadOnlyList<ToolLine> Before);

public static class CallChecks
{
    // The checks that can run on this call, in a fixed order; the same record and settings always give the same answer
    public static CodeCheckRun Run(CallRecord record, CallMeasures? measures, IReadOnlyList<SecondLine>? second, CodeCheckSettings settings)
    {
        var x = new Ctx(record, settings);
        var findings = new List<CodeFinding>();
        var ran = new List<string>();
        var skipped = new List<CodeCheckSkip>();
        foreach (var id in CodeCheckSettings.CheckNames)
        {
            if (!settings.Checks.TryGetValue(id, out var config) || !config.On)
                continue;
            var why = id switch
            {
                "repeat_sentence" => Repeats(x, config, findings),
                "stacked_questions" => StackedQuestions(x, config, findings),
                "ungrounded_save" => UngroundedSave(x, config, findings, second),
                "heard_differently" => HeardDifferently(x, config, findings, second),
                "long_silence" => LongSilence(x, config, findings, measures),
                "slow_replies" => SlowReplies(x, config, findings, measures),
                "talk_over" => TalkOver(x, config, findings),
                "call_lingered" => CallLingered(x, config, findings),
                _ => $"no such check: {id}",
            };
            if (why is null)
                ran.Add(id);
            else
                skipped.Add(new CodeCheckSkip(id, why));
        }
        return new CodeCheckRun(findings.OrderBy(f => f.Line ?? int.MaxValue).ThenBy(f => f.Check, StringComparer.Ordinal).ToList(), ran, skipped);
    }

    // Whether a tool step worked, from its result: true when a key of toolSuccess.trueKeys is true and no key of falseKeys is there; false when one of them says it failed; null when the
    // result says nothing either way (no result kept)
    public static bool? Succeeded(ToolLine tool, CodeCheckSettings settings)
    {
        if (string.IsNullOrWhiteSpace(tool.Result))
            return null;
        JsonObject? result;
        try { result = JsonNode.Parse(tool.Result) as JsonObject; }
        catch (JsonException) { return null; }
        if (result is null)
            return null;
        if (settings.FailureKeys.Any(k => result[k] is not null))
            return false;
        foreach (var key in settings.SuccessKeys)
            if (result[key] is JsonValue v && v.TryGetValue<bool>(out var ok))
                return ok;
        return null;
    }

    // For every save that worked (a tool with the role "commit"): the steps before it that had worked
    public static IReadOnlyList<CommitSteps> StepsBeforeSaves(CallRecord record, CodeCheckSettings settings)
    {
        var tools = record.Tools.OrderBy(t => t.AtMs).ToList();
        var result = new List<CommitSteps>();
        for (var i = 0; i < tools.Count; i++)
            if (settings.IsRole(tools[i].Name, "commit") && Succeeded(tools[i], settings) == true)
                result.Add(new CommitSteps(tools[i], tools.Take(i).Where(t => Succeeded(t, settings) == true).ToList()));
        return result;
    }

    // ── what the checks look at ─────────────────────────────────────────────────────────

    private sealed class Ctx
    {
        public CodeCheckSettings S { get; }
        public CallRecord R { get; }
        public List<TranscriptLine> Lines { get; }
        public List<ToolLine> Tools { get; }

        public Ctx(CallRecord record, CodeCheckSettings settings)
        {
            R = record;
            S = settings;
            Lines = record.Transcript.OrderBy(l => l.AtMs).ToList();   // the review numbers its lines in this order (a stable sort)
            Tools = record.Tools.OrderBy(t => t.AtMs).ToList();
        }

        public bool IsAgent(int i) => Lines[i].Who is "agent" or "assistant";
        public bool IsCaller(int i) => Lines[i].Who == "caller";
        public bool Ignored(int i) => Lines[i].Note is { Length: > 0 } n && S.IgnoreNotes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        // A tool step belongs to the first assistant line at or after its time: the reply it was made for (it is logged with the time of the caller's turn that started the reply)
        public int ReplyOf(ToolLine tool)
        {
            for (var i = 0; i < Lines.Count; i++)
                if (IsAgent(i) && Lines[i].AtMs >= tool.AtMs)
                    return i;
            return -1;
        }

        public bool ReplyHasRole(int line, string role) => Tools.Any(t => S.IsRole(t.Name, role) && ReplyOf(t) == line);

        public IEnumerable<int> AssistantReplies() => Enumerable.Range(0, Lines.Count).Where(i => IsAgent(i) && !Ignored(i));
    }

    private static void Add(List<CodeFinding> findings, CheckConfig config, string check, int? line, string text, JsonObject evidence, string? severity = null) =>
        findings.Add(new CodeFinding(check, config.Kind, line, severity ?? config.Severity, text, evidence, config.NeedsHuman));

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // ── repeat_sentence ─────────────────────────────────────────────────────────────────

    private sealed record Said(string Text, HashSet<string> Words);

    private static bool Same(Said a, Said b, int minWords, double similarity) => a.Words.Count >= minWords && b.Words.Count >= minWords && TextTools.Jaccard(a.Words, b.Words) >= similarity;

    // The same sentence said twice in one reply, or again in the replies that follow (the same sentence three times in a row is a loop). A reply that holds a read-back is left out:
    // reading the details again after a correction is right.
    private static string? Repeats(Ctx x, CheckConfig c, List<CodeFinding> findings)
    {
        int minWords = (int)c.N("minWords"), loopAt = (int)c.N("loopAt");
        double similarity = c.N("similarity");
        var replies = new List<(int Line, List<Said> Sentences)>();
        foreach (var i in x.AssistantReplies())
        {
            var sentences = TextTools.Sentences(x.Lines[i].Text, x.S.SentenceEnds, x.S.QuestionMarks).Select(s => new Said(s.Text, TextTools.Tokens(s.Text).ToHashSet())).Where(s => s.Words.Count >= minWords).ToList();
            replies.Add((i, x.ReplyHasRole(i, "confirm") ? [] : sentences));
        }

        foreach (var (line, sentences) in replies)
        {
            var twice = sentences.Where((a, i) => sentences.Skip(i + 1).Any(b => Same(a, b, minWords, similarity))).FirstOrDefault();   // one finding for a reply
            if (twice is not null)
                Add(findings, c, "repeat_sentence", line + 1, "The same sentence is said twice in one reply.", new JsonObject { ["sentence"] = Clip(twice.Text, 160), ["times"] = 2 });
        }

        // A sentence said again counts when it is most of the later reply: a closing question that ends every answer ("anything else?") is a habit of the flow, not a loop.
        double minShare = c.N("minShare");
        bool Mostly(int reply, Said sentence)
        {
            var all = TextTools.Tokens(x.Lines[replies[reply].Line].Text).Count;
            return all > 0 && TextTools.Tokens(sentence.Text).Count / (double)all >= minShare;
        }
        var chains = new List<(int Last, int Times, int First, Said Sentence)>();
        for (var r = 0; r < replies.Count; r++)
            for (var n = 0; n < replies[r].Sentences.Count; n++)
            {
                var sentence = replies[r].Sentences[n];
                if (r > 0 && replies[r - 1].Sentences.Any(s => Same(s, sentence, minWords, similarity)))
                    continue;                                    // it continues a chain that began earlier: counted from the start
                if (replies[r].Sentences.Take(n).Any(s => Same(s, sentence, minWords, similarity)))
                    continue;                                    // a copy in the same reply: its chain is the first copy's
                var last = r;
                while (last + 1 < replies.Count && replies[last + 1].Sentences.Any(s => Same(s, sentence, minWords, similarity)) && Mostly(last + 1, sentence))
                    last++;
                if (last > r)
                    chains.Add((last, last - r + 1, r, sentence));
            }

        // one finding for a reply: the longest chain that ends in it
        foreach (var chain in chains.GroupBy(ch => ch.Last).Select(g => g.OrderByDescending(ch => ch.Times).ThenByDescending(ch => ch.Sentence.Text.Length).First()))
        {
            var loop = chain.Times >= loopAt;
            Add(findings, c, "repeat_sentence", replies[chain.Last].Line + 1,
                loop ? $"The same sentence is said {chain.Times} times in a row (a loop)." : "The same sentence is said again in the next reply.",
                new JsonObject { ["sentence"] = Clip(chain.Sentence.Text, 160), ["times"] = chain.Times, ["firstLine"] = replies[chain.First].Line + 1 }, c.Sev(loop ? "loopSeverity" : "againSeverity"));
        }
        return null;
    }

    // ── stacked_questions ───────────────────────────────────────────────────────────────

    // One reply that asks two different questions: the caller can answer only one. Worse after a read-back (the caller is asked to confirm and then asked for something else).
    private static string? StackedQuestions(Ctx x, CheckConfig c, List<CodeFinding> findings)
    {
        foreach (var i in x.AssistantReplies())
        {
            var distinct = new List<Said>();
            foreach (var q in TextTools.Sentences(x.Lines[i].Text, x.S.SentenceEnds, x.S.QuestionMarks).Where(s => s.Question))
            {
                var said = new Said(q.Text, TextTools.Tokens(q.Text).ToHashSet());
                if (said.Words.Count > 0 && !distinct.Any(d => TextTools.Jaccard(d.Words, said.Words) >= 0.85))
                    distinct.Add(said);
            }
            if (distinct.Count < 2)
                continue;
            var afterConfirm = x.ReplyHasRole(i, "confirm");
            Add(findings, c, "stacked_questions", i + 1,
                afterConfirm ? "A reply that reads the details back also asks another question, so the caller cannot answer both." : $"One reply asks {distinct.Count} different questions.",
                new JsonObject { ["questions"] = new JsonArray(distinct.Select(d => (JsonNode?)Clip(d.Text, 120)).ToArray()), ["afterReadBack"] = afterConfirm },
                afterConfirm ? c.Sev("afterConfirmSeverity") : null);
        }
        return null;
    }

    // ── ungrounded_save ─────────────────────────────────────────────────────────────────

    // A tool that saves free text (the role "free_text") saved words the caller never introduced. What the assistant itself had said does not count as the caller's; a number does.
    private static string? UngroundedSave(Ctx x, CheckConfig c, List<CodeFinding> findings, IReadOnlyList<SecondLine>? second)
    {
        var saves = x.Tools.Where(t => x.S.IsRole(t.Name, "free_text")).ToList();
        if (saves.Count == 0)
            return null;
        if (saves.All(t => string.IsNullOrWhiteSpace(t.Args)))
            return "the tool arguments were not kept in this call's record";
        var minNew = (int)c.N("minNewWords");
        foreach (var save in saves.Where(t => !string.IsNullOrWhiteSpace(t.Args)))
        {
            var text = string.Join(" ", TextTools.Strings(save.Args!));
            var saved = TextTools.Tokens(text).ToHashSet();
            var caller = new HashSet<string>();
            var assistant = new HashSet<string>();
            for (var i = 0; i < x.Lines.Count; i++)
            {
                if (x.Lines[i].AtMs > save.AtMs || x.Ignored(i))
                    continue;
                (x.IsCaller(i) ? caller : x.IsAgent(i) ? assistant : null)?.UnionWith(TextTools.Tokens(x.Lines[i].Text));
            }
            foreach (var line in second ?? [])
                if (line.Who == "caller" && line.End * 1000 <= save.AtMs + 1000)
                    caller.UnionWith(TextTools.Tokens(line.Text));
            var fresh = saved.Where(w => caller.Contains(w) && (TextTools.IsNumber(w) || !assistant.Contains(w))).ToList();
            if (fresh.Count >= minNew)
                continue;
            var line1 = x.ReplyOf(save);
            Add(findings, c, "ungrounded_save", line1 < 0 ? null : line1 + 1, "The system saved text that holds nothing the caller said (it may be an empty message).",
                new JsonObject { ["tool"] = save.Name, ["saved"] = Clip(text, 200), ["newWords"] = fresh.Count });
        }
        return null;
    }

    // ── heard_differently ───────────────────────────────────────────────────────────────

    // The live transcript and the second one differ on the same caller turn. The code never says which is right: it gives both. The turns are matched by time.
    private static string? HeardDifferently(Ctx x, CheckConfig c, List<CodeFinding> findings, IReadOnlyList<SecondLine>? second)
    {
        if (second is null)
            return "there is no second transcript for this call";
        double minDifference = c.N("minDifference"), tolerance = c.N("toleranceSeconds");
        var heard = second.Where(l => l.Who == "caller").OrderBy(l => l.Start).ToList();
        for (var i = 0; i < x.Lines.Count; i++)
        {
            if (!x.IsCaller(i) || x.Ignored(i))
                continue;
            double end = x.Lines[i].AtMs / 1000.0, start = i > 0 ? x.Lines[i - 1].AtMs / 1000.0 : 0;
            var other = string.Join(" ", heard.Where(l => l.End > start && l.End <= end + tolerance).Select(l => l.Text));
            string a = string.Concat(TextTools.Tokens(x.Lines[i].Text)), b = string.Concat(TextTools.Tokens(other));
            if (a.Length < 2 || b.Length < 2)
                continue;
            if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))
                continue;                                    // one holds the other: the two recognisers cut the turn in different places
            var distance = TextTools.Distance(a, b);
            var difference = distance / (double)Math.Max(Math.Min(a.Length, 400), Math.Min(b.Length, 400));
            if (distance < c.N("minChars") || difference < minDifference)
                continue;
            Add(findings, c, "heard_differently", i + 1, $"live: {Clip(x.Lines[i].Text, 150)} | second: {Clip(other, 150)}",
                new JsonObject { ["live"] = Clip(x.Lines[i].Text, 150), ["second"] = Clip(other, 150), ["difference"] = Math.Round(difference, 2) });
        }
        return null;
    }

    // ── audio and counts ────────────────────────────────────────────────────────────────

    private static string? LongSilence(Ctx x, CheckConfig c, List<CodeFinding> findings, CallMeasures? measures)
    {
        if (measures is null)
            return "there is no usable recording to measure";
        double seconds = c.N("seconds");
        var cutoff = x.R.Transfer is { } t ? t.AtMs / 1000.0 : double.MaxValue;   // once the caller is with a person, a silence is theirs
        foreach (var gap in measures.Gaps.Where(g => g.To - g.From >= seconds && g.From < cutoff && !CallersOwn(x, g)).OrderByDescending(g => g.To - g.From).Take((int)c.N("most")).OrderBy(g => g.From))
        {
            var next = x.Lines.FindIndex(l => l.AtMs / 1000.0 >= gap.From);
            Add(findings, c, "long_silence", next < 0 ? null : next + 1, $"Nobody spoke for about {gap.To - gap.From:0} seconds.",
                new JsonObject { ["fromSeconds"] = Math.Round(gap.From, 1), ["toSeconds"] = Math.Round(gap.To, 1) });
        }
        return null;
    }

    // A silence is the caller's own when the call was waiting for them: keys were typed or pressed during it (a passcode takes time), or the assistant's last words before it were a
    // question and the assistant did not speak next. A silence after a statement ("one moment"), or after the caller spoke, is the assistant's.
    private static bool CallersOwn(Ctx x, (double From, double To) gap)
    {
        var end = x.Lines.FindIndex(l => l.AtMs / 1000.0 >= gap.To - 1.0);
        if (Enumerable.Range(0, x.Lines.Count).Any(i => x.IsCaller(i) && x.Ignored(i) && x.Lines[i].AtMs / 1000.0 >= gap.From - 0.5 && x.Lines[i].AtMs / 1000.0 <= gap.To + 1.0))
            return true;
        var before = x.Lines.FindLastIndex(l => l.AtMs / 1000.0 <= gap.From + 1.0);
        return before >= 0 && x.IsAgent(before) && (end < 0 || !x.IsAgent(end)) && TextTools.Sentences(x.Lines[before].Text, x.S.SentenceEnds, x.S.QuestionMarks).LastOrDefault().Question;
    }

    private static string? SlowReplies(Ctx x, CheckConfig c, List<CodeFinding> findings, CallMeasures? measures)
    {
        if (measures is null)
            return "there is no usable recording to measure";
        if (measures.MedianResponseSeconds is { } median && median >= c.N("medianSeconds"))
            Add(findings, c, "slow_replies", null, $"The assistant took about {median:0.#} seconds to answer, typically.", new JsonObject { ["medianSeconds"] = Math.Round(median, 1) });
        if (measures.MaxResponseSeconds is { } longest && longest >= c.N("longestSeconds"))
            Add(findings, c, "slow_replies", null, $"The longest wait for an answer was about {longest:0.#} seconds.", new JsonObject { ["longestSeconds"] = Math.Round(longest, 1) });
        return null;
    }

    private static string? TalkOver(Ctx x, CheckConfig c, List<CodeFinding> findings)
    {
        var stats = ConversationStats.From(x.R);
        var count = (int)c.N("count");
        if (stats.Interruptions >= count)
            Add(findings, c, "talk_over", null, $"The caller interrupted the assistant {stats.Interruptions} times.", new JsonObject { ["interruptions"] = stats.Interruptions });
        if (stats.CutOffReplies >= count)
            Add(findings, c, "talk_over", null, $"{stats.CutOffReplies} replies were cut off before they were finished.", new JsonObject { ["cutOffReplies"] = stats.CutOffReplies });
        return null;
    }

    // ── call_lingered ───────────────────────────────────────────────────────────────────

    // The assistant ended the call (a step with the role "hang_up") but the line stayed open: the caller spoke again, or the call went on for seconds after the last reply
    private static string? CallLingered(Ctx x, CheckConfig c, List<CodeFinding> findings)
    {
        var hangUp = x.Tools.LastOrDefault(t => x.S.IsRole(t.Name, "hang_up"));
        if (hangUp is null)
            return "the assistant did not end this call itself";
        if (x.R.Transfer is not null)
            return "the call was passed to a person";
        var last = x.ReplyOf(hangUp);
        if (last < 0)
            return null;
        var later = Enumerable.Range(last + 1, Math.Max(0, x.Lines.Count - last - 1)).Where(i => x.IsCaller(i) && !x.Ignored(i)).ToList();
        if (later.Count > 0)
        {
            Add(findings, c, "call_lingered", later[0] + 1, "The caller spoke after the assistant had ended the call.", new JsonObject { ["linesAfter"] = later.Count });
            return null;
        }
        var line = x.Lines[last];
        var speech = x.R.TurnLog.FirstOrDefault(t => t.Turn == line.Turn)?.SpeechSeconds ?? TextTools.Tokens(line.Text).Count * 0.4;
        if (x.R.DurationSeconds is { } duration && duration - (line.AtMs / 1000.0 + speech) is var after && after >= c.N("seconds"))
            Add(findings, c, "call_lingered", last + 1, $"The call stayed open about {after:0} seconds after the last reply.", new JsonObject { ["secondsAfter"] = Math.Round(after, 1) });
        return null;
    }
}

// Words, sentences and distances, the same for every language: letters and digits by Unicode, the marks that end a sentence from the settings
internal static class TextTools
{
    // Words in lower case. An apostrophe inside a word joins it. Scripts written without spaces (Han, Kana, Thai) give one word per character.
    public static List<string> Tokens(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        void Flush()
        {
            if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                if (Unspaced(rune.Value))
                {
                    Flush();
                    words.Add(rune.ToString());
                }
                else
                    current.Append(rune.ToString().ToLowerInvariant());
            }
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
                current.Append(rune.ToString());
            else if (rune.Value is '\'' or '’')
                continue;
            else
                Flush();
        }
        Flush();
        return words;
    }

    private static bool Unspaced(int c) => c is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0x3040 and <= 0x30FF or >= 0x0E00 and <= 0x0E7F;

    public static bool IsNumber(string word) => word.All(char.IsDigit);

    public static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0;
        var shared = a.Count(b.Contains);
        return shared / (double)(a.Count + b.Count - shared);
    }

    // The sentences of a text, each with whether it ended in a question mark. A mark ends a sentence when white space or the end of the text follows it, so "1.5" and "5 p.m." stay
    // whole; a mark of a script that has no spaces after it (。？) always ends one.
    public static List<(string Text, bool Question)> Sentences(string text, string ends, string questions)
    {
        var result = new List<(string, bool)>();
        var sentence = new StringBuilder();
        var question = false;
        void Flush()
        {
            var s = sentence.ToString().Trim();
            if (s.Any(char.IsLetterOrDigit))
                result.Add((s, question));
            sentence.Clear();
            question = false;
        }
        for (var i = 0; i < text.Length; i++)
        {
            sentence.Append(text[i]);
            if (!ends.Contains(text[i]))
                continue;
            question |= questions.Contains(text[i]);
            while (i + 1 < text.Length && ends.Contains(text[i + 1]))
            {
                i++;
                sentence.Append(text[i]);
                question |= questions.Contains(text[i]);
            }
            if (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1]) || text[i] >= 128)
                Flush();
        }
        Flush();
        return result;
    }

    // Every piece of text in a JSON value (the arguments of a tool call)
    public static IEnumerable<string> Strings(string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException) { return [json]; }
        return Walk(node);
    }

    private static IEnumerable<string> Walk(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var s):
                yield return s;
                break;
            case JsonObject o:
                foreach (var child in o.SelectMany(p => Walk(p.Value)))
                    yield return child;
                break;
            case JsonArray a:
                foreach (var child in a.SelectMany(Walk))
                    yield return child;
                break;
        }
    }

    // How many characters have to change to turn one text into the other (the first 400 characters of each)
    public static int Distance(string a, string b)
    {
        a = a.Length > 400 ? a[..400] : a;
        b = b.Length > 400 ? b[..400] : b;
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var row = new int[b.Length + 1];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
                row[j] = Math.Min(Math.Min(row[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = row;
        }
        return previous[b.Length];
    }
}
