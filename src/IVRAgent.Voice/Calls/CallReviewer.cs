using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Diagnostics;
using IVRAgent.Application.Options;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Calls;

// ── the model, behind a seam so that everything else can be tried without it ─────────────────────────────

public sealed record ReviewModelRequest(string Model, string System, string User, JsonObject Schema, int MaxOutputTokens, string Tag, string? ReasoningEffort = null);

public sealed record ReviewModelAnswer(string? Content, string? Refusal, string Model, int PromptTokens, int CachedTokens, int CompletionTokens, long Ms);

public interface IReviewModel
{
    // One request, one answer. A failure of the service throws (VoiceServiceException): the job is then tried again.
    Task<ReviewModelAnswer> AskAsync(ReviewModelRequest request, CancellationToken ct);
}

// OpenAI chat completions with a strict JSON schema. The key is read from OpenAI:ApiKey and goes in a header only.
public sealed class OpenAiReviewModel : IReviewModel
{
    private readonly HttpClient _http;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiReviewModel> _logger;

    public OpenAiReviewModel(HttpClient http, IOptions<OpenAiOptions> options, ILogger<OpenAiReviewModel> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<ReviewModelAnswer> AskAsync(ReviewModelRequest request, CancellationToken ct)
    {
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new VoiceServiceException(OpenAiChat.Service, "OpenAI:ApiKey missing");

        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.System },
                new JsonObject { ["role"] = "user", ["content"] = request.User }),
            ["max_completion_tokens"] = request.MaxOutputTokens,
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "call_review", ["strict"] = true, ["schema"] = request.Schema.DeepClone() },
            },
        };
        // how much the model thinks before it answers (none, low, medium, high): empty leaves the model's own default. More thinking costs more output tokens (they count against MaxOutputTokens too).
        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
            body["reasoning_effort"] = request.ReasoningEffort.Trim();
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions") { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(message, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var reason = ServicePing.Redact(ServicePing.ErrorMessage(text), key) ?? response.StatusCode.ToString();
                _logger.LogWarning("POSTCALL [{Tag}] the review request FAILED {Status} in {Ms} ms: {Reason}", request.Tag, (int)response.StatusCode, watch.ElapsedMilliseconds, reason);
                throw new VoiceServiceException(OpenAiChat.Service, reason, (int)response.StatusCode);
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var choice = root.GetProperty("choices")[0].GetProperty("message");
            var usage = root.GetProperty("usage");
            return new ReviewModelAnswer(
                choice.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                choice.TryGetProperty("refusal", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null,
                root.TryGetProperty("model", out var m) ? m.GetString() ?? request.Model : request.Model,
                usage.TryGetProperty("prompt_tokens", out var p) ? p.GetInt32() : 0,
                usage.TryGetProperty("prompt_tokens_details", out var d) && d.TryGetProperty("cached_tokens", out var ct2) ? ct2.GetInt32() : 0,
                usage.TryGetProperty("completion_tokens", out var o) ? o.GetInt32() : 0,
                watch.ElapsedMilliseconds);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new VoiceServiceException(OpenAiChat.Service, $"the review request timed out after {_http.Timeout.TotalSeconds:0} s");
        }
    }
}

// ── the review ─────────────────────────────────────────────────────────────────────────────────

// Status: ok, or needs_check when a check of the code found something to look at (the review is kept either way)
public sealed record CallReview(JsonObject Analytics, string Status, string? CheckNotes, string Model, string PromptVersion, string Flow,
    int PromptTokens, int CachedTokens, int CompletionTokens, decimal? CostUsd, long LatencyMs, int Lines);

// Asks the model for one structured review of a finished call and checks the answer against what the system recorded. The model is shown the facts, numbers measured in code and the
// numbered transcript; it fills a strict JSON form that comes entirely from Data/post-call.json (the common form plus the fields of the flow the call ended in). The code then
// removes citations that do not exist, keeps scores in 0-100, works out the bands, compares the outcome with the facts by the file's rules and fills every missing key from the
// form's defaults. It knows no business: what a field means is in the file.
public sealed class CallReviewer
{
    private readonly IReviewModel _model;
    private readonly PostCallInstructionsFile _instructions;
    private readonly AgentOptions _agent;
    private readonly OpenAiOptions _openAi;
    private readonly ILogger<CallReviewer> _logger;

    public CallReviewer(IReviewModel model, PostCallInstructionsFile instructions, IOptions<AgentOptions> agent, IOptions<OpenAiOptions> openAi, ILogger<CallReviewer> logger)
    {
        _model = model;
        _instructions = instructions;
        _agent = agent.Value;
        _openAi = openAi.Value;
        _logger = logger;
    }

    public async Task<CallReview> ReviewAsync(CallRecord record, CallMeasures? measures, IReadOnlyList<SecondLine>? second, CancellationToken ct)
    {
        var rules = _instructions.Current;
        var endFlow = record.Collected?.Flow ?? record.Flow;
        var form = rules.FormFor(endFlow, record.Flow);
        var settings = rules.CodeChecksFor(endFlow, record.Flow);
        var checks = CallChecks.Run(record, measures, second, settings);   // exact checks first: the model is told what they found. They look at the live transcript only: a person's lines are never in it.
        var team = TeamLinesOf(rules, record, second);   // the part passed to a person, when it was written down: reviewed on its own
        var packet = ReviewPacketBuilder.Build(record, measures, second, checks, settings, team);
        var system = string.Join("\n", rules.Rules.Concat(team.Count > 0 ? rules.TeamPart!.Rules : [])) + (form.Focus.Length > 0 ? $"\n\nAbout this flow ({endFlow}): {form.Focus}" : "");
        var annotated = Annotated(rules, form, team.Count > 0);
        var options = _agent.PostCall.Analysis;
        var modelName = string.IsNullOrWhiteSpace(options.Model) ? _openAi.Model : options.Model.Trim();
        var tag = CallTrace.Tag(record.CallSid);

        var answer = await _model.AskAsync(new ReviewModelRequest(modelName, system, packet.Text, Strict(annotated), Math.Max(500, options.MaxOutputTokens), tag, options.ReasoningEffort), ct);
        if (answer.Refusal is { } refusal)
            throw new InvalidOperationException("the model refused to review the call: " + Clip(refusal, 200));
        if (string.IsNullOrWhiteSpace(answer.Content))
            throw new InvalidOperationException("the model's answer had no content (it may have run out of tokens)");

        JsonObject given;
        try { given = JsonNode.Parse(answer.Content) as JsonObject ?? throw new JsonException("the answer is not a JSON object"); }
        catch (JsonException ex) { throw new InvalidOperationException("the model's answer is not valid JSON: " + ex.Message); }

        var review = (JsonObject)Merge(Defaults(Strict(annotated)), given)!;
        var notes = new List<string>();
        Check(annotated, review, record, Sources(record, second, team), rules, notes);
        var codeChecks = AddCodeChecks(review, checks, settings, rules);
        if (team.Count > 0)
            RaiseNeedsHuman(review, rules.TeamPart!);
        RaiseByRules(review, rules.NeedsHumanRules);

        var analytics = new JsonObject
        {
            ["v"] = 1,
            ["promptVersion"] = rules.PromptVersion,
            ["model"] = answer.Model,
            ["flow"] = endFlow,
            ["lines"] = packet.Lines,
            ["teamLines"] = team.Count,   // lines of the part passed to a person, numbered after the transcript's (0: the call had none)
            ["review"] = review,
            ["measured"] = measures is null ? null : MeasuredJson(measures, packet.HelloLines),
            ["conversation"] = ConversationStats.From(record).ToJson(),
            ["checks"] = new JsonArray(notes.Select(n => (JsonNode?)n).ToArray()),
            ["codeChecks"] = codeChecks,
        };
        var cost = Cost(answer.PromptTokens, answer.CachedTokens, answer.CompletionTokens);
        _logger.LogInformation("POSTCALL [{Tag}] reviewed by {Model}: {Tokens} tokens in, {Out} out, {Ms} ms, {Notes} check note(s)", tag, answer.Model, answer.PromptTokens, answer.CompletionTokens, answer.Ms, notes.Count);
        return new CallReview(analytics, notes.Count == 0 ? "ok" : "needs_check", notes.Count == 0 ? null : Clip(string.Join("; ", notes), 390), answer.Model, rules.PromptVersion, endFlow ?? "",
            answer.PromptTokens, answer.CachedTokens, answer.CompletionTokens, cost, answer.Ms, packet.Lines);
    }

    // A team member's part that needs a look (the field the instructions name) makes the call need a person too: the model is told so (T7) but does not always do it, and the lists of calls that
    // need a person are made from needs_human
    private static void RaiseNeedsHuman(JsonObject review, TeamPartInstructions part)
    {
        if (part.NeedsHuman is not { } name || review[part.Field]?[name] is not JsonObject look || look["value"] is not JsonValue v || !v.TryGetValue<bool>(out var on) || !on || review["needs_human"] is not JsonObject person)
            return;
        person["value"] = true;
        if (string.IsNullOrWhiteSpace(person["reason"]?.ToString()))
            person["reason"] = string.IsNullOrWhiteSpace(look["reason"]?.ToString()) ? "the part with the team member needs a look" : look["reason"]!.ToString();
    }

    // The file's needsHumanRules: the model is told in words when a call needs a person (rules 24 and 31) and in real calls left it false while it had itself found the caller only partly helped
    // with no firm next step. The values it gave decide, by the rules of the file, never the code's own idea of a call.
    private static void RaiseByRules(JsonObject review, IReadOnlyList<NeedsHumanRule> rules)
    {
        if (review["needs_human"] is not JsonObject person)
            return;
        foreach (var rule in rules)
        {
            if (!rule.When.All(c => c.Values.Contains(ValueAt(review, c.Path) ?? "") != c.Not))
                continue;
            person["value"] = true;
            if (string.IsNullOrWhiteSpace(person["reason"]?.ToString()))
                person["reason"] = rule.Reason;
            return;
        }
    }

    private static string? ValueAt(JsonNode review, string path)
    {
        var node = review;
        foreach (var part in path.Split('.'))
            if ((node as JsonObject)?[part] is { } next)
                node = next;
            else
                return null;
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    // The findings of the exact checks go into the review next to the model's (never over them). A finding that needs a person makes needs_human true; the highest score the
    // assistant may have follows the worst finding (the caps are in the file). The code compares the two transcripts itself, so the model's own list of differences is not used.
    private static JsonObject AddCodeChecks(JsonObject review, CodeCheckRun checks, CodeCheckSettings settings, PostCallInstructions rules)
    {
        var summary = checks.ToJson(findings: false);
        review["code_checks"] = new JsonArray(checks.Findings.Select(f => (JsonNode?)f.ToJson()).ToArray());

        if (checks.Ran.Contains("heard_differently") && review["recognition_flags"] is JsonArray flags && flags.Count > 0)
        {
            summary["modelRecognitionFlagsDropped"] = flags.Count;
            flags.Clear();
        }
        if (checks.Findings.FirstOrDefault(f => f.NeedsHuman) is { } needs && review["needs_human"] is JsonObject person)
        {
            person["value"] = true;
            if (string.IsNullOrWhiteSpace(person["reason"]?.ToString()))
                person["reason"] = needs.Text;
        }
        if (settings.CapFor(checks.Findings) is { } cap && review["indicators"]?["assistant"] is JsonObject assistant && assistant["score"] is JsonValue v && v.TryGetValue<int>(out var score) && score > cap)
        {
            assistant["score"] = cap;
            assistant["band"] = rules.Band(cap);
            summary["assistantScoreCapped"] = new JsonObject { ["from"] = score, ["to"] = cap };
        }
        return summary;
    }

    // The part of the call passed to a person, in words: the second transcript of the whole-call recording, picked out by the stretches of the recording (WholeCallTimeline.TeamPart). Empty unless the
    // instructions have a "teamPart" and a team member really spoke (a stretch of ringing alone has no words). The same lines, in the same order, are what the drawer shows.
    public static IReadOnlyList<TeamLine> TeamLinesOf(PostCallInstructions rules, CallRecord record, IReadOnlyList<SecondLine>? second)
    {
        if (rules.TeamPart is null || second is null || record.WholeRecording is not { Status: WholeCallRecording.Downloaded, OffsetMs: { } offset } whole)
            return [];
        var lines = WholeCallTimeline.TeamPart(second, whole.Segments, offset);
        return lines.Any(l => l.Who == "person") ? lines : [];
    }

    // What the review cost at the rates of Agent:CallHistory:Rates (null unless the three model rates are set)
    private decimal? Cost(int prompt, int cached, int completion)
    {
        var r = _agent.CallHistory.Rates;
        if (r.LlmInputPerMillionTokens is not { } input || r.LlmCachedPerMillionTokens is not { } cache || r.LlmOutputPerMillionTokens is not { } output)
            return null;
        return Math.Round((prompt - cached) * input / 1_000_000m + cached * cache / 1_000_000m + completion * output / 1_000_000m, 5);
    }

    // ── the form ─────────────────────────────────────────────────────────────────────────

    // The form as the file describes it, with its markers: the common fields, and the flow's own fields under flow_form. A copy: the instructions are never changed.
    // team: the call has a part passed to a person, so the form also asks about it (the object of the instructions' "teamPart", under its own key)
    public static JsonObject Annotated(PostCallInstructions rules, FlowForm form, bool team = false)
    {
        var properties = (JsonObject)rules.Form.DeepClone();
        properties["flow_form"] = new JsonObject { ["type"] = "object", ["properties"] = form.Fields.DeepClone() };
        if (team && rules.TeamPart is { } part)
            properties[part.Field] = new JsonObject { ["type"] = "object", ["properties"] = part.Fields.DeepClone() };
        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    // The form as the model is given it: every object closed and with all its properties required (what a strict schema asks), and the markers taken out
    public static JsonObject Strict(JsonObject annotated)
    {
        var copy = (JsonObject)annotated.DeepClone();
        Close(copy);
        return copy;
    }

    public static JsonObject Schema(PostCallInstructions rules, FlowForm form, bool team = false) => Strict(Annotated(rules, form, team));

    private static void Close(JsonObject schema)
    {
        foreach (var key in schema.Select(p => p.Key).Where(k => k.StartsWith("x-", StringComparison.Ordinal)).ToList())
            schema.Remove(key);
        if (schema["properties"] is JsonObject properties)
        {
            schema["additionalProperties"] = false;
            schema["required"] = new JsonArray(properties.Select(p => (JsonNode?)p.Key).ToArray());
            foreach (var (_, child) in properties)
                if (child is JsonObject c)
                    Close(c);
        }
        if (schema["items"] is JsonObject items)
            Close(items);
    }

    // ── defaults and merge ───────────────────────────────────────────────────────────────

    // Every key of the form with an empty value: the answer is merged into it so that every key always exists
    public static JsonNode? Defaults(JsonObject schema)
    {
        var type = schema["type"];
        var names = type is JsonArray a ? a.Select(x => x?.GetValue<string>()).ToList() : [type?.GetValue<string>()];
        if (names.Contains("null"))
            return null;
        switch (names.FirstOrDefault())
        {
            case "object":
                var obj = new JsonObject();
                foreach (var (name, child) in (JsonObject)schema["properties"]!)
                    obj[name] = Defaults((JsonObject)child!);
                return obj;
            case "array":
                return new JsonArray();
            case "boolean":
                return false;
            case "integer":
            case "number":
                return 0;
            default:
                return schema["enum"] is JsonArray values && values.Count > 0 ? values.Select(v => v?.GetValue<string>()).FirstOrDefault(v => v == "unknown") ?? values[0]!.GetValue<string>() : "";
        }
    }

    public static JsonNode? Merge(JsonNode? defaults, JsonNode? given)
    {
        if (defaults is JsonObject d && given is JsonObject g)
        {
            var merged = new JsonObject();
            foreach (var (name, value) in d)
                merged[name] = g.ContainsKey(name) ? Merge(value, g[name]) : value?.DeepClone();
            return merged;
        }
        return given?.DeepClone() ?? defaults?.DeepClone();
    }

    // ── checks ───────────────────────────────────────────────────────────────────────────

    // What the review's claims are checked against: who said each numbered line, and everything the caller said (live and second transcript) or the system saved
    private sealed record ReviewSources(IReadOnlyList<string> Speakers, string CallerText, string SavedText)
    {
        public int Lines => Speakers.Count;
    }

    // team: the lines of the part passed to a person; they are numbered after the transcript's, and their speaker is "team" (the team member) or "caller", so that an entry about the team member
    // can only cite a team member's line, and one about the assistant only the assistant's
    private static ReviewSources Sources(CallRecord record, IReadOnlyList<SecondLine>? second, IReadOnlyList<TeamLine> team)
    {
        var lines = record.Transcript.OrderBy(l => l.AtMs).ToList();
        var caller = lines.Where(l => l.Who == "caller").Select(l => l.Text).Concat(second?.Where(l => l.Who == "caller").Select(l => l.Text) ?? []);
        var speakers = lines.Select(l => l.Who == "agent" ? "assistant" : l.Who).Concat(team.Select(l => l.Who == "person" ? "team" : "caller")).ToList();
        return new ReviewSources(speakers, string.Join(" ", caller), string.Join(" ", record.Collected?.Known.Values ?? []));
    }

    private void Check(JsonObject annotated, JsonObject review, CallRecord record, ReviewSources sources, PostCallInstructions rules, List<string> notes)
    {
        var state = new CheckState(sources, rules);
        Walk(annotated, review, null, null, state);
        if (state.Removed > 0)
            notes.Add($"{state.Removed} cited line number(s) did not exist and were removed");
        if (state.WrongSpeaker > 0)
            notes.Add($"{state.WrongSpeaker} entr{(state.WrongSpeaker == 1 ? "y" : "ies")} cited a line said by the wrong side and {(state.WrongSpeaker == 1 ? "was" : "were")} removed");
        if (state.Ungrounded > 0)
            notes.Add($"{state.Ungrounded} detail(s) the caller never gave (not in the caller's words or the saved details) were removed");
        notes.AddRange(state.ScoreNotes);

        // the outcome must agree with what the system recorded, by the rules of the file
        foreach (var rule in rules.OutcomeRules)
        {
            JsonNode? node = review;
            foreach (var part in rule.Path.Split('.'))
                node = (node as JsonObject)?[part];
            var value = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (value is not null && rule.Values.Contains(value) && !Holds(rule.Require, record))
                notes.Add(rule.Note.Replace("{value}", value));
        }
    }

    private static bool Holds(string fact, CallRecord record) => fact switch
    {
        "requestSaved" => record.Collected?.RequestSubmitted == true,
        "transferAnswered" => record.Transfer?.Outcome == "completed",
        "transferNotAnswered" => record.Transfer is { } t && t.Outcome != "completed",
        _ => true,
    };

    private sealed class CheckState(ReviewSources sources, PostCallInstructions rules)
    {
        public ReviewSources Sources { get; } = sources;
        public int Lines => Sources.Lines;
        public PostCallInstructions Rules { get; } = rules;
        public int Removed;
        public int WrongSpeaker;
        public int Ungrounded;
        public bool SaidBy(JsonNode? n, string side) => n is JsonValue v && v.TryGetValue<int>(out var number) && number >= 1 && number <= Lines && Sources.Speakers[number - 1] == side;

        // A value the caller never gave: none of its words are in what the caller said or the system saved (a number: its last 7 digits)
        public bool Grounded(string value)
        {
            var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
            if (digits.Length >= 7)
                return new string((Sources.CallerText + " " + Sources.SavedText).Where(char.IsAsciiDigit).ToArray()).Contains(digits[^7..], StringComparison.Ordinal);
            var wanted = Words(value);
            var have = Words(Sources.CallerText + " " + Sources.SavedText);
            return wanted.Count == 0 || wanted.Count(have.Contains) >= Math.Ceiling(wanted.Count * 0.6);
        }

        private static HashSet<string> Words(string text) => System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant().Replace("'", ""), "[a-z0-9]+").Select(m => m.Value).ToHashSet();
        public List<string> ScoreNotes { get; } = [];
        public bool InRange(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var number) && number >= 1 && number <= Lines;
    }

    // a field whose type lists "null" ("type": ["integer", "null"])
    private static bool AllowsNull(JsonObject schema) => schema["type"] is JsonArray types && types.Any(t => t is JsonValue v && v.TryGetValue<string>(out var name) && name == "null");

    private static bool Marked(JsonObject schema, string marker) => schema[marker] is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    // The markers in the form tell what a number means: x-evidence (a list of line numbers that must exist), x-line (the line an entry of a list is about: an entry about a line that
    // does not exist is dropped), x-score (a whole number 0-100, with its band worked out next to it)
    private static void Walk(JsonObject schema, JsonNode? value, JsonNode? parent, string? key, CheckState state)
    {
        if (Marked(schema, "x-evidence") && value is JsonArray evidence)
        {
            var side = schema["x-speaker"]?.GetValue<string>();
            for (var i = evidence.Count - 1; i >= 0; i--)
                if (!state.InRange(evidence[i]))
                {
                    evidence.RemoveAt(i);
                    state.Removed++;
                }
                else if (side is not null && !state.SaidBy(evidence[i], side))
                {
                    evidence.RemoveAt(i);
                    state.WrongSpeaker++;
                }
        }

        // a detail the caller is said to have given must be in the caller's words (or the saved details): the assistant's own organisation, say, is never the caller's company
        if (Marked(schema, "x-grounded") && parent is JsonObject owner && key is not null && value is JsonValue given && given.TryGetValue<string>(out var text) && text.Length > 0 && !state.Grounded(text))
        {
            owner[key] = null;
            state.Ungrounded++;
        }

        if (Marked(schema, "x-score") && parent is JsonObject holder && key is not null)
        {
            if (value is null && AllowsNull(schema))
            {
                // a part with nothing to judge (a caller who said nothing) has no score: left empty, with no band
                holder[key] = null;
                holder.Remove("band");
            }
            else
            {
                var score = value is JsonValue v && v.TryGetValue<int>(out var s) ? s : 0;
                if (score < 0 || score > 100)
                    state.ScoreNotes.Add($"a score of {score} was outside 0-100 and was limited");
                score = Math.Clamp(score, 0, 100);
                holder[key] = score;
                holder["band"] = state.Rules.Band(score);
            }
        }

        if (schema["properties"] is JsonObject properties && value is JsonObject obj)
            foreach (var (name, child) in properties)
                if (child is JsonObject childSchema)
                {
                    // a score sits one level down (indicators.caller.score): its name for the notes is the group's
                    Walk(childSchema, obj[name], obj, name, state);
                }

        if (schema["items"] is JsonObject items && value is JsonArray array)
        {
            // x-speaker: the line must have been said by that side; x-not-speaker: it must not have been (the assistant's findings never cite a team member's line)
            var lineFields = (items["properties"] as JsonObject)?.Where(p => p.Value is JsonObject o && Marked(o, "x-line"))
                .Select(p => (Name: p.Key, Side: ((JsonObject)p.Value!)["x-speaker"]?.GetValue<string>(), Not: ((JsonObject)p.Value!)["x-not-speaker"]?.GetValue<string>())).ToList() ?? [];
            for (var i = array.Count - 1; i >= 0; i--)
            {
                if (lineFields.Count > 0 && array[i] is JsonObject entry && lineFields.Any(f => !state.InRange(entry[f.Name])))
                {
                    array.RemoveAt(i);
                    state.Removed++;
                    continue;
                }
                if (lineFields.Count > 0 && array[i] is JsonObject spoken && lineFields.Any(f => (f.Side is not null && !state.SaidBy(spoken[f.Name], f.Side)) || (f.Not is not null && state.SaidBy(spoken[f.Name], f.Not))))
                {
                    array.RemoveAt(i);
                    state.WrongSpeaker++;
                    continue;
                }
                // an entry the model itself marked as not a real finding (a yes/no field of the entry, named by the file) is discarded: that is what the field is for
                if (schema["items"]?["x-drop-when"] is JsonObject drop && array[i] is JsonObject entryToCheck && drop.Any(d => entryToCheck[d.Key] is JsonValue v && v.ToString() == d.Value?.GetValue<string>()))
                {
                    array.RemoveAt(i);
                    continue;
                }
                Walk(items, array[i], array, null, state);
            }
        }
    }

    private static JsonObject MeasuredJson(CallMeasures m, IReadOnlyList<int> hellos) => new()
    {
        ["audioSeconds"] = m.AudioSeconds,
        ["assistantTalkSeconds"] = m.AssistantTalkSeconds,
        ["callerTalkSecondsEstimate"] = m.CallerTalkSeconds,
        ["assistantTalkPct"] = m.AssistantTalkPct,
        ["silencePct"] = m.SilencePct,
        ["gaps3sOrMore"] = new JsonArray(m.Gaps.Select(g => (JsonNode?)new JsonArray(g.From, g.To)).ToArray()),
        ["longestGapSeconds"] = m.LongestGapSeconds,
        ["medianResponseSeconds"] = m.MedianResponseSeconds,
        ["maxResponseSeconds"] = m.MaxResponseSeconds,
        ["talkOverSeconds"] = m.TalkOverSeconds,
        ["callerHelloLines"] = new JsonArray(hellos.Select(n => (JsonNode?)n).ToArray()),
        ["note"] = "the assistant's numbers are exact; the caller's talk is estimated from the signal level",
    };

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}
