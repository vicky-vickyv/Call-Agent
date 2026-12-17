using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// One caller turn, whole (8 Dec 2026): what the caller said, the state before, every request to the model with what it was given and what it gave
// back, every lookup with its values and result, the state after and what was spoken. Written as one JSON line per turn to Agent:TraceFolder
// (empty: no trace). It holds the caller's own data, so the folder is for a machine the team controls; a passcode is never written:
// the arguments of a verifying lookup are hidden by its name and its argument list (HideArguments), and every secret value the turn knows of is then
// taken out of the whole line before it is written (Redacted).
public sealed class TurnTrace
{
    public string At { get; } = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff");
    public required string Call { get; init; }
    public required int Turn { get; init; }
    public int Attempt { get; init; }   // which reply of the call: a turn answered again (more words joined it) has two
    public string? Outcome { get; set; }   // spoken, cancelled, failed, or replaced (made but never confirmed as heard)
    public required string Flow { get; init; }
    public required string Heard { get; init; }
    public required object StateBefore { get; init; }
    public List<object> Requests { get; } = [];
    public List<object> Lookups { get; } = [];
    public List<string> Notes { get; } = [];
    public List<object> Evidence { get; } = [];   // every figure the lookups of the turn gave, with what it is (Phase 8)
    public List<object> Said { get; } = [];       // each sentence spoken and the evidence it rests on (the application's own lines carry their ids, the model's are read)
    // The decision path of the turn (Stage 2, 9 Dec 2026): what the model proposed, what the application made of it, the lookup it planned, what came back, and each
    // check the words passed. Names, kinds, counts and ids of evidence only: the values of arguments are not repeated here (ArgumentInfo), nor the rows of a result
    public List<object> Decisions { get; } = [];
    public string? Delivery { get; set; }   // what became of the reply: sent in full, interrupted (how much was heard), or never spoken
    public object? StateAfter { get; set; }
    public string? Spoke { get; set; }
    public List<string>? Guarded { get; set; }

    public const string Hidden = "[hidden]";
    private const string SharedPasscodeName = "sharedPasscode";

    // the verifying lookups (by name) and the arguments each takes: whatever the model puts in them is a secret
    private readonly Dictionary<string, string[]> _verifying = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);

    public void Verifying(string name, IEnumerable<string> arguments) { lock (_secrets) _verifying[name] = [.. arguments]; }

    // a value that must not appear anywhere in the line: its digits (the passcode is keypad digits)
    public void Secret(string? value)
    {
        var digits = new string((value ?? "").Where(char.IsAsciiDigit).ToArray());
        if (digits.Length >= 4)
            lock (_secrets)
                _secrets.Add(digits);
    }

    public bool IsVerifying(string? name) { lock (_secrets) return name is not null && _verifying.ContainsKey(name); }

    // The arguments of a call as they may be written. A verifying lookup, called by its own name or from inside another call ("reply": { "lookup":
    // { "query": ..., "args": ... } }), keeps only the names its schema declares, each hidden: nothing the model typed in survives, whatever it called it.
    public string HideArguments(string tool, string argumentsJson)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(argumentsJson); }
        catch (JsonException)
        {
            Remember(argumentsJson);
            return Hidden;
        }
        if (IsVerifying(tool))
        {
            Remember(node);
            return HiddenArguments(tool).ToJsonString(Json);
        }
        return HideNested(node) ? node!.ToJsonString(Json) : argumentsJson;
    }

    private JsonObject HiddenArguments(string query)
    {
        string[] names;
        lock (_secrets)
            names = _verifying.GetValueOrDefault(query) ?? [];
        return new JsonObject(names.Select(n => KeyValuePair.Create(n, (JsonNode?)Hidden)));
    }

    private bool HideNested(JsonNode? node)
    {
        var changed = false;
        if (node is JsonObject o)
        {
            if (o["query"] is JsonValue q && q.TryGetValue<string>(out var query) && IsVerifying(query))
            {
                foreach (var (key, value) in o.ToList())
                    if (key != "query")
                    {
                        Remember(value);
                        o.Remove(key);
                    }
                o["args"] = HiddenArguments(query);
                return true;
            }
            foreach (var (_, value) in o.ToList())
                changed |= HideNested(value);
        }
        else if (node is JsonArray a)
            foreach (var value in a)
                changed |= HideNested(value);
        return changed;
    }

    private void Remember(JsonNode? node)
    {
        if (node is JsonObject o)
            foreach (var (_, value) in o)
                Remember(value);
        else if (node is JsonArray a)
            foreach (var value in a)
                Remember(value);
        else if (node is not null)
            Secret(node.ToString());
    }

    private void Remember(string text) => Secret(text);

    // Values bound to a lookup. A verifying lookup's own arguments and the shared passcode are hidden by name
    public Dictionary<string, string?> SafeValues(string? query, IReadOnlyDictionary<string, string?> values)
    {
        string[] declared;
        lock (_secrets)
            declared = query is null ? [] : _verifying.GetValueOrDefault(query) ?? [];
        return values.ToDictionary(v => v.Key, v =>
        {
            if (!declared.Contains(v.Key, StringComparer.OrdinalIgnoreCase) && !v.Key.Equals(SharedPasscodeName, StringComparison.OrdinalIgnoreCase)
                && !v.Key.Contains("passcode", StringComparison.OrdinalIgnoreCase))
                return v.Value;
            Secret(v.Value);
            return Hidden;
        });
    }

    private static readonly string[] DigitWords = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];

    // the ways a known secret can be written: "123456", "1 2 3 4 5 6", "one two three four five six"
    private IReadOnlyList<string> Forms()
    {
        lock (_secrets)
            return [.. _secrets.SelectMany(s => new[] { "", " ", "-", ", " }.Select(sep => string.Join(sep, s.ToCharArray()))
                .Concat(new[] { " ", "-", ", " }.Select(sep => string.Join(sep, s.Select(c => DigitWords[c - '0'])))))];
    }

    // the last pass over the whole line: a secret repeated in any other field (a reply, a log line, a result) is taken out
    private JsonNode? Redacted(JsonNode? node, IReadOnlyList<string> forms)
    {
        switch (node)
        {
            case JsonObject o:
                return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Redacted(p.Value, forms))));
            case JsonArray a:
                return new JsonArray(a.Select(v => Redacted(v, forms)).ToArray());
            case JsonValue v when v.TryGetValue<string>(out var text):
                return forms.Aggregate(text, (t, form) => t.Replace(form, Hidden, StringComparison.OrdinalIgnoreCase));
            default:
                return node is not null && forms.Contains(node.ToJsonString()) ? Hidden : node?.DeepClone();
        }
    }

    // The line as it is written
    public string Line()
    {
        JsonNode? node;
        lock (Requests)
            lock (Lookups)
                lock (Decisions)
                    node = JsonSerializer.SerializeToNode(this, Json);
        return Redacted(node, Forms())!.ToJsonString(Json);
    }

    // a lookup may finish on another thread than the request that asked for it
    public void AddRequest(object request) { lock (Requests) Requests.Add(request); }
    public void AddLookup(object lookup) { lock (Lookups) Lookups.Add(lookup); }
    public void AddDecision(string stage, object detail) { lock (Decisions) Decisions.Add(new { stage, detail }); }

    // What became of a reply after its trace was written (the caller cut it off while its audio was still playing): one more small line for the same turn
    public static void WriteDelivery(string folder, string call, int turn, int attempt, string delivery)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var line = new JsonObject { ["At"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff"), ["Call"] = call, ["Turn"] = turn, ["Attempt"] = attempt, ["DeliveryUpdate"] = delivery }.ToJsonString(Json);
            lock (FileGate)
                File.AppendAllText(Path.Combine(folder, $"trace-{DateTime.UtcNow:yyyy-MM-dd}.jsonl"), line + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // a trace never stops a call
        }
    }

    private static readonly object FileGate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private int _written;

    // once: a trace is one reply, and what arrives after it was written is not added to another one
    public void Write(string folder, string outcome)
    {
        if (Interlocked.Exchange(ref _written, 1) != 0)
            return;
        Outcome = outcome;
        try
        {
            Directory.CreateDirectory(folder);
            var line = Line();
            lock (FileGate)
                File.AppendAllText(Path.Combine(folder, $"trace-{DateTime.UtcNow:yyyy-MM-dd}.jsonl"), line + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // a trace never stops a call
        }
    }

    // A caller's typed entry (a passcode) never goes into a trace: the words of typed digits are replaced
    public static string Safe(string? text) => text is null ? "" : KeypadText.IsTyped(text) ? "[keypad entry]" : text;

}

// The model streamer of a traced brain: each request and its answer go into the turn being traced (if any)
internal sealed class TracingChat(IChatStreamer inner, Func<TurnTrace?> current) : IChatStreamer
{
    public string? Model => inner.Model;

    public Task WarmAsync(CancellationToken ct = default) => inner.WarmAsync(ct);

    public async IAsyncEnumerable<ChatDelta> StreamAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string tag,
        [EnumeratorCancellation] CancellationToken ct = default, string? forceTool = null)
    {
        var trace = current();
        var watch = Stopwatch.StartNew();
        var text = new System.Text.StringBuilder();
        var calls = new List<object>();
        ChatUsage? usage = null;
        var finished = false;
        try
        {
            await foreach (var delta in inner.StreamAsync(messages, tools, tag, ct, forceTool).WithCancellation(ct))
            {
                switch (delta)
                {
                    case TextDelta t:
                        text.Append(t.Text);
                        break;
                    case ToolCallsDelta made:
                        calls.AddRange(made.Calls.Select(c => (object)new { name = c.Name, arguments = trace?.HideArguments(c.Name, c.ArgumentsJson) }));
                        break;
                    case UsageDelta u:
                        usage = u.Usage;
                        break;
                }
                yield return delta;
            }
            finished = true;
        }
        finally
        {
            trace?.AddRequest(new
            {
                ms = watch.ElapsedMilliseconds,
                finished,
                forceTool,
                tools = tools?.Select(t => t.Name).ToList(),
                given = trace is null ? null : messages.Select(m => new { role = m.Role, content = TurnTrace.Safe(m.Content), toolCalls = m.ToolCalls?.Select(c => new { name = c.Name, arguments = trace.HideArguments(c.Name, c.ArgumentsJson) }).ToList(), toolCallId = m.ToolCallId }).ToList(),
                returned = new { text = text.ToString(), calls },
                usage = usage is null ? null : new { prompt = usage.Prompt, cached = usage.Cached, completion = usage.Completion, model = usage.Model },
            });
        }
    }
}
