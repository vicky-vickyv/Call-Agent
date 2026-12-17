using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// What is asked about a call that ended in one flow, besides the form every review has. Fields: field name -> its JSON-schema fragment.
public sealed record FlowForm(string Focus, JsonObject Fields, JsonObject? CodeChecks = null);

// A rule that ties a value of the form to what the system recorded: when the value at Path is one of Values, the fact named by Require must hold, else the review needs a check
public sealed record OutcomeRule(string Path, IReadOnlyList<string> Values, string Require, string Note);

// A rule that makes needs_human true when the values the model gave agree with it (the model is told the same thing in words, and does not always do it): every condition of When must hold,
// a condition holding when the value at Path is one of Values (Not: is none of them). Reason is what is written when the model gave none.
public sealed record NeedsHumanCondition(string Path, IReadOnlyList<string> Values, bool Not);
public sealed record NeedsHumanRule(IReadOnlyList<NeedsHumanCondition> When, string Reason);

// How a list of the form becomes rows of the issue table: every entry of the list at Field is one row of the given Kind; Line, Type and Severity name the entry's fields that fill
// those columns; Text names the fields whose words make up the row's text; SkipWhen: an entry whose field has the given value is left out of the issue table (it stays in the
// review's JSON).
public sealed record IssueMapping(string Field, string Kind, string? Line, string? Type, string? Severity, IReadOnlyList<string> Text, IReadOnlyDictionary<string, string> SkipWhen);

// How the part of a call passed to a person is reviewed (Data/post-call.json "teamPart"). Asked only for a call that has that part written down: Field is the review's key for it, Rules are added
// to the common ones, Fields are the properties of that object (JSON-schema fragments with the same markers as the form), and Issues map its lists to rows of the issue table (the Field of
// a mapping is a path from the review's root, such as "team_review.promises"). NeedsHuman: the field of that object ({ value, reason }) whose value true makes the call's needs_human true.
public sealed record TeamPartInstructions(string Field, IReadOnlyList<string> Rules, JsonObject Fields, IReadOnlyList<IssueMapping> Issues, string? NeedsHuman = null);

// The instructions of the review, as data (Data/post-call.json): the rules, the whole form (every field is a JSON-schema fragment, with the markers x-evidence, x-line and x-score
// that tell the checks what a number means), the extra fields of each flow, the rules that tie the outcome to the facts, the score bands and a version that is stored with every
// review. The code decides when to ask and checks the answer; what is asked, and in which words, is here.
public sealed partial class PostCallInstructions
{
    public required string PromptVersion { get; init; }
    public required int GreenFrom { get; init; }
    public required int OrangeFrom { get; init; }
    public required IReadOnlyList<string> Rules { get; init; }
    public required JsonObject Form { get; init; }
    public required IReadOnlyList<OutcomeRule> OutcomeRules { get; init; }

    // Values of the review that make needs_human true whatever the model said about it (Data/post-call.json "needsHumanRules"); none when the file has no such section
    public IReadOnlyList<NeedsHumanRule> NeedsHumanRules { get; init; } = [];
    public required IReadOnlyList<IssueMapping> Issues { get; init; }
    public required IReadOnlyDictionary<string, FlowForm> Flows { get; init; }

    // The exact checks made by code (CallChecks): thresholds, the roles of the tools, the marks that end a sentence (Data/post-call.json "codeChecks"); none when the file has no such section
    public CodeCheckSettings CodeChecks { get; init; } = CodeCheckSettings.Off;

    // The review of the part of a call passed to a person (Data/post-call.json "teamPart"); null when the file has no such section: such a call is then reviewed as any other
    public TeamPartInstructions? TeamPart { get; init; }

    // The code checks of the flow the call ended in, else of the flow it started in: the common settings with that flow's own changes laid over them
    public CodeCheckSettings CodeChecksFor(string? endFlow, string? startFlow) => CodeChecks.With(FormFor(endFlow, startFlow).CodeChecks);

    // The facts an outcome rule may require (the code knows how to look each one up in the call's record)
    public static readonly IReadOnlyList<string> Facts = ["requestSaved", "transferAnswered", "transferNotAnswered"];

    private static readonly string[] SchemaTypes = ["string", "integer", "number", "boolean", "object", "array", "null"];

    // The form of the flow the call ended in, else of the flow it started in, else "default"
    public FlowForm FormFor(string? endFlow, string? startFlow) =>
        (endFlow is not null && Flows.TryGetValue(endFlow, out var end) ? end : null)
        ?? (startFlow is not null && Flows.TryGetValue(startFlow, out var start) ? start : null)
        ?? Flows.GetValueOrDefault("default") ?? new FlowForm("", new JsonObject());

    public string Band(int score) => score >= GreenFrom ? "green" : score >= OrangeFrom ? "orange" : "red";

    // A file that is not valid is refused with the reason (the loader then keeps the last good one)
    public static PostCallInstructions Parse(string json)
    {
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                   ?? throw new FormatException("the file is not a JSON object");
        string Need(string name) => root[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : throw new FormatException($"\"{name}\" is missing");

        var bands = root["bands"] as JsonObject ?? throw new FormatException("\"bands\" is missing");
        int green = bands["green"] is JsonValue g && g.TryGetValue<int>(out var gv) ? gv : throw new FormatException("bands.green is missing");
        int orange = bands["orange"] is JsonValue o && o.TryGetValue<int>(out var ov) ? ov : throw new FormatException("bands.orange is missing");
        if (!(0 < orange && orange < green && green <= 100))
            throw new FormatException("bands: 0 < orange < green <= 100 is needed");

        var rules = (root["rules"] as JsonArray ?? throw new FormatException("\"rules\" is missing"))
            .Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(x => x.Length > 0).ToList();
        if (rules.Count == 0)
            throw new FormatException("\"rules\" is empty");

        var form = root["form"] as JsonObject ?? throw new FormatException("\"form\" is missing");
        if (form.Count == 0)
            throw new FormatException("\"form\" is empty");
        CheckFields("form", form);

        var outcomeRules = new List<OutcomeRule>();
        foreach (var rule in (root["outcomeRules"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var require = rule["require"]?.GetValue<string>() ?? "";
            if (!Facts.Contains(require))
                throw new FormatException($"outcomeRules: \"{require}\" is not one of {string.Join(", ", Facts)}");
            var path = rule["path"]?.GetValue<string>() ?? "";
            if (!PathInForm(form, path))
                throw new FormatException($"outcomeRules: \"{path}\" is not a field of the form");
            outcomeRules.Add(new OutcomeRule(path, (rule["values"] as JsonArray ?? []).Select(v => v?.GetValue<string>() ?? "").Where(v => v.Length > 0).ToList(), require,
                rule["note"]?.GetValue<string>() ?? "the outcome does not agree with the facts"));
        }

        var needsHumanRules = new List<NeedsHumanRule>();
        foreach (var rule in (root["needsHumanRules"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var when = new List<NeedsHumanCondition>();
            foreach (var condition in (rule["when"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var path = condition["path"]?.GetValue<string>() ?? "";
                if (!PathInForm(form, path))
                    throw new FormatException($"needsHumanRules: \"{path}\" is not a field of the form");
                var values = (condition["values"] as JsonArray ?? []).Select(v => v?.GetValue<string>() ?? "").Where(v => v.Length > 0).ToList();
                if (values.Count == 0)
                    throw new FormatException($"needsHumanRules: \"{path}\" needs values");
                when.Add(new NeedsHumanCondition(path, values, condition["not"] is JsonValue n && n.TryGetValue<bool>(out var not) && not));
            }
            if (when.Count == 0)
                throw new FormatException("needsHumanRules: a rule needs a \"when\" with at least one condition");
            needsHumanRules.Add(new NeedsHumanRule(when, rule["reason"]?.GetValue<string>()?.Trim() is { Length: > 0 } reason ? reason : "the review's own values call for a person"));
        }

        var issues = ParseIssues("issues", root["issues"], field => form.ContainsKey(field) && form[field]?["type"]?.ToString() == "array");

        TeamPartInstructions? teamPart = null;
        if (root["teamPart"] is JsonObject team)
        {
            var field = team["field"] is JsonValue fv && fv.TryGetValue<string>(out var fieldName) ? fieldName.Trim() : "";
            if (!PlainName().IsMatch(field))
                throw new FormatException("teamPart.field is missing or is not a plain field name (lower case letters and _)");
            if (form.ContainsKey(field) || field == "flow_form")
                throw new FormatException($"teamPart.field \"{field}\" is already a field of the form");
            var teamRules = (team["rules"] as JsonArray ?? []).Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(x => x.Length > 0).ToList();
            if (teamRules.Count == 0)
                throw new FormatException("teamPart.rules is missing or empty");
            var teamFields = team["form"] as JsonObject ?? throw new FormatException("teamPart.form is missing");
            if (teamFields.Count == 0)
                throw new FormatException("teamPart.form is empty");
            CheckFields("teamPart.form", teamFields);
            var teamIssues = ParseIssues("teamPart.issues", team["issues"], path =>
            {
                var parts = path.Split('.');
                return parts.Length == 2 && parts[0] == field && teamFields[parts[1]]?["type"]?.ToString() == "array";
            });
            var needsHuman = team["needsHuman"] is JsonValue nv && nv.TryGetValue<string>(out var flag) && flag.Trim().Length > 0 ? flag.Trim() : null;
            if (needsHuman is not null && teamFields[needsHuman]?["properties"]?["value"]?["type"]?.ToString() != "boolean")
                throw new FormatException($"teamPart.needsHuman: \"{needsHuman}\" is not an object of the team form with a yes/no \"value\"");
            teamPart = new TeamPartInstructions(field, teamRules, (JsonObject)teamFields.DeepClone(), teamIssues, needsHuman);
        }

        var codeChecks = CodeCheckSettings.Parse(root["codeChecks"] as JsonObject);
        var flows = new Dictionary<string, FlowForm>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in root["flows"] as JsonObject ?? [])
        {
            var fields = node?["fields"] as JsonObject ?? new JsonObject();
            CheckFields($"flows.{name}", fields);
            var changes = node?["codeChecks"] as JsonObject;
            try { codeChecks.With(changes); }
            catch (FormatException ex) { throw new FormatException($"flows.{name}: {ex.Message}"); }
            flows[name] = new FlowForm(node?["focus"]?.GetValue<string>()?.Trim() ?? "", (JsonObject)fields.DeepClone(), (JsonObject?)changes?.DeepClone());
        }

        return new PostCallInstructions
        {
            PromptVersion = Need("promptVersion"), GreenFrom = green, OrangeFrom = orange, Rules = rules, Form = (JsonObject)form.DeepClone(), OutcomeRules = outcomeRules, NeedsHumanRules = needsHumanRules, Issues = issues, Flows = flows, CodeChecks = codeChecks,
            TeamPart = teamPart,
        };
    }

    // The mappings of a list of the form to the issue table; isList says whether a mapping's Field names a list that exists
    private static List<IssueMapping> ParseIssues(string where, JsonNode? list, Func<string, bool> isList)
    {
        var issues = new List<IssueMapping>();
        foreach (var map in (list as JsonArray ?? []).OfType<JsonObject>())
        {
            var field = map["field"]?.GetValue<string>() ?? "";
            if (!isList(field))
                throw new FormatException($"{where}: \"{field}\" is not a list of the form");
            var kind = map["kind"]?.GetValue<string>() ?? "";
            if (!PlainName().IsMatch(kind))
                throw new FormatException($"{where}: \"{kind}\" is not a plain kind name");
            issues.Add(new IssueMapping(field, kind, map["line"]?.GetValue<string>(), map["type"]?.GetValue<string>(), map["severity"]?.GetValue<string>(),
                (map["text"] as JsonArray ?? []).Select(t => t?.GetValue<string>() ?? "").Where(t => t.Length > 0).ToList(),
                (map["skipWhen"] as JsonObject ?? []).ToDictionary(p => p.Key, p => p.Value?.GetValue<string>() ?? "")));
        }
        return issues;
    }

    // "outcome.value": the dotted path names fields of the form
    private static bool PathInForm(JsonObject form, string path)
    {
        JsonNode? node = form;
        foreach (var part in path.Split('.'))
        {
            node = (node as JsonObject)?[part] is { } field ? field : (node as JsonObject)?["properties"]?[part];
            if (node is null)
                return false;
        }
        return true;
    }

    private static void CheckFields(string where, JsonObject fields)
    {
        foreach (var (name, schema) in fields)
        {
            if (!PlainName().IsMatch(name))
                throw new FormatException($"{where}: \"{name}\" is not a plain field name (lower case letters and _)");
            CheckSchema($"{where}.{name}", schema);
        }
    }

    private static void CheckSchema(string where, JsonNode? node)
    {
        if (node is not JsonObject schema)
            throw new FormatException($"{where}: a field is a JSON-schema object");
        var types = schema["type"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var t) => new List<string> { t },
            JsonArray a => a.Select(x => x?.GetValue<string>() ?? "").ToList(),
            _ => throw new FormatException($"{where}: \"type\" is missing"),
        };
        if (types.Any(t => !SchemaTypes.Contains(t)))
            throw new FormatException($"{where}: type {string.Join("/", types)} is not one of {string.Join(", ", SchemaTypes)}");
        if (schema["enum"] is JsonArray { Count: 0 })
            throw new FormatException($"{where}: an enum needs values");
        if (types.Contains("object"))
            CheckFields(where, schema["properties"] as JsonObject ?? throw new FormatException($"{where}: an object needs properties"));
        if (types.Contains("array"))
            CheckSchema(where + "[]", schema["items"] ?? throw new FormatException($"{where}: an array needs items"));
    }

    [GeneratedRegex("^[a-z][a-z_]{0,40}$")]
    private static partial Regex PlainName();
}

// Gives the instructions to whoever needs them, reading the file again when it has changed (no restart), like the policy. A file that has become invalid is logged and the last
// good one stays in use; with no good one yet, asking for them throws (a job then fails and is tried again).
public sealed class PostCallInstructionsFile
{
    private readonly string _path;
    private readonly ILogger<PostCallInstructionsFile> _logger;
    private readonly object _gate = new();
    private PostCallInstructions? _current;
    private DateTime _stamp = DateTime.MinValue;
    private string? _lastProblem;

    public PostCallInstructionsFile(IOptions<AgentOptions> options, Microsoft.Extensions.Hosting.IHostEnvironment host, ILogger<PostCallInstructionsFile> logger)
    {
        var file = string.IsNullOrWhiteSpace(options.Value.PostCall.Analysis.File) ? "Data/post-call.json" : options.Value.PostCall.Analysis.File.Trim();
        _path = Path.IsPathRooted(file) ? file : Path.Combine(host.ContentRootPath, file);
        _logger = logger;
    }

    public PostCallInstructionsFile(string path, ILogger<PostCallInstructionsFile>? logger = null)
    {
        _path = path;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PostCallInstructionsFile>.Instance;
    }

    public PostCallInstructions Current
    {
        get
        {
            lock (_gate)
            {
                DateTime stamp;
                try { stamp = File.GetLastWriteTimeUtc(_path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stamp = DateTime.MinValue; }

                if (_current is null || stamp != _stamp)
                {
                    try
                    {
                        _current = PostCallInstructions.Parse(File.ReadAllText(_path));
                        _stamp = stamp;
                        _lastProblem = null;
                        _logger.LogInformation("POSTCALL instructions {Version} read from {File}", _current.PromptVersion, _path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
                    {
                        if (_current is null)
                            throw new InvalidOperationException($"the post-call instructions ({_path}) cannot be used: {ex.Message}", ex);
                        _stamp = stamp;   // do not read a file that is wrong again until it changes
                        if (_lastProblem != ex.Message)
                            _logger.LogError("POSTCALL the instructions file {File} changed but cannot be used ({Error}): the last good version {Version} stays in use", _path, ex.Message, _current.PromptVersion);
                        _lastProblem = ex.Message;
                    }
                }
                return _current;
            }
        }
    }
}
