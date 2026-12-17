using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Diagnostics;

namespace IVRAgent.Voice.Llm;

// Chat with OpenAI (POST /v1/chat/completions): a whole conversation with tools, the answer as it is written (Server-Sent Events)
public sealed class OpenAiChat : IChatStreamer
{
    public const string Service = "OpenAI";
    public static readonly Uri BaseAddress = new("https://api.openai.com/");

    private readonly HttpClient _http;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiChat> _logger;

    public OpenAiChat(HttpClient http, IOptions<OpenAiOptions> options, ILogger<OpenAiChat> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    // One cheap request so the connection (DNS, TLS, HTTP/2) is open when the first real request comes
    public string? Model => _options.Model;

    public async Task WarmAsync(CancellationToken ct = default)
    {
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            return;
        var watch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/models/{Uri.EscapeDataString(_options.Model)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            _logger.LogDebug("LLM connection warmed in {Ms} ms ({Status})", watch.ElapsedMilliseconds, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogDebug("LLM warm-up did not finish: {Error}", ex.Message);   // the real request will connect by itself
        }
    }

    // The answer to a whole conversation, piece by piece as GPT writes it. The first piece usually arrives
    // 300-600 ms after the request, against 1.5-2 s for the finished reply. When the model decides to call
    // functions, their calls arrive as one ToolCallsDelta at the end of the stream (their arguments come in
    // fragments, so they are only complete then); each fragment is also passed on at once as a ToolArgumentsDelta.
    // forceTool makes the model call that function and nothing else (tool_choice).
    public async IAsyncEnumerable<ChatDelta> StreamAsync(
        IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string tag,
        [EnumeratorCancellation] CancellationToken ct = default, string? forceTool = null)
    {
        var key = _options.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new VoiceServiceException(Service, "OpenAI:ApiKey missing: add it to appsettings.local.json");

        var body = new Dictionary<string, object>
        {
            ["model"] = _options.Model,
            ["messages"] = ToWire(messages),
            ["max_completion_tokens"] = _options.MaxTokens,
            ["temperature"] = _options.Temperature,
            ["stream"] = true,
            ["stream_options"] = new { include_usage = true },   // the last event reports the tokens, and how many came from the cache
        };
        if (ToolsToWire(tools) is { } wireTools)
        {
            body["tools"] = wireTools;
            if (forceTool is not null && tools!.Any(t => t.Name == forceTool))
                body["tool_choice"] = new { type = "function", function = new { name = forceTool } };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        _logger.LogDebug("LLM [{Tag}] stream request model={Model} messages={Count} tools={Tools} last=\"{Last}\"",
            tag, _options.Model, messages.Count, tools?.Count ?? 0, messages.Count > 0 ? KeypadText.Masked(messages[^1].Content) : "");
        var watch = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("LLM [{Tag}] FAILED: no answer within {Ms} ms", tag, watch.ElapsedMilliseconds);
            throw new VoiceServiceException(Service, $"timed out after {_http.Timeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("LLM [{Tag}] FAILED: {Error}", tag, ex.Message);
            throw new VoiceServiceException(Service, $"could not reach {_http.BaseAddress?.Host}: {ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct);
                var reason = ServicePing.Redact(ServicePing.ErrorMessage(error), key) ?? response.StatusCode.ToString();
                _logger.LogWarning("LLM [{Tag}] FAILED {Status} in {Ms} ms: {Reason}", tag, (int)response.StatusCode, watch.ElapsedMilliseconds, reason);
                throw new VoiceServiceException(Service, reason, (int)response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            var pending = new SortedDictionary<int, PendingCall>();
            long firstMs = -1;
            int pieces = 0, chars = 0;
            ChatUsage? usage = null;

            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;
                var data = line[5..].Trim();
                if (data == "[DONE]")
                    break;

                if (data.Contains("\"usage\"", StringComparison.Ordinal) && ParseUsage(data) is { } seen)
                    usage = seen;

                var (text, fragments) = ParseEvent(data);
                foreach (var fragment in fragments)
                {
                    if (!pending.TryGetValue(fragment.Index, out var call))
                        pending[fragment.Index] = call = new PendingCall();
                    call.Id ??= fragment.Id;
                    call.Name ??= fragment.Name;
                    call.Arguments.Append(fragment.Arguments);
                    if (fragment.Arguments.Length > 0 && call.Name is { } functionName)
                    {
                        if (firstMs < 0)
                            firstMs = watch.ElapsedMilliseconds;
                        pieces++;
                        chars += fragment.Arguments.Length;
                        yield return new ToolArgumentsDelta(fragment.Index, functionName, fragment.Arguments);
                    }
                }

                if (string.IsNullOrEmpty(text))
                    continue;
                if (firstMs < 0)
                    firstMs = watch.ElapsedMilliseconds;
                pieces++;
                chars += text.Length;
                yield return new TextDelta(text);
            }

            _logger.LogInformation("LLM [{Tag}] stream done: first text after {First} ms, finished after {Total} ms, {Chars} characters in {Pieces} pieces, {Calls} tool call(s) ({Model}){Tokens}",
                tag, firstMs, watch.ElapsedMilliseconds, chars, pieces, pending.Count, _options.Model,
                usage is { } u ? $", prompt {u.Prompt} tokens ({u.Cached} from the cache), {u.Completion} written" : "");

            if (usage is { } reported)
                yield return new UsageDelta(reported);

            if (pending.Count > 0)
                yield return new ToolCallsDelta(pending.Values
                    .Select((c, i) => new ToolCall(c.Id ?? $"call_{i}", c.Name ?? "", c.Arguments.ToString()))
                    .ToList());
        }
    }

    // The usage of a stream's last event: prompt tokens, how many of them were read from OpenAI's prompt cache (cheaper and faster), and the tokens written
    public static ChatUsage? ParseUsage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                return null;
            var prompt = usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
            var cached = usage.TryGetProperty("prompt_tokens_details", out var d) && d.ValueKind == JsonValueKind.Object
                         && d.TryGetProperty("cached_tokens", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
            var completion = usage.TryGetProperty("completion_tokens", out var w) && w.TryGetInt32(out var wv) ? wv : 0;
            var model = doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            return new ChatUsage(prompt, cached, completion, string.IsNullOrWhiteSpace(model) ? null : model);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class PendingCall
    {
        public string? Id;
        public string? Name;
        public StringBuilder Arguments { get; } = new();
    }

    // The conversation as OpenAI wants it: plain messages, assistant messages with their tool_calls, tool results
    public static object[] ToWire(IReadOnlyList<ChatMessage> messages) =>
        messages.Select(m =>
        {
            var wire = new Dictionary<string, object> { ["role"] = m.Role, ["content"] = m.Content };
            if (m.ToolCalls is { Count: > 0 } calls)
                wire["tool_calls"] = calls.Select(c => new { id = c.Id, type = "function", function = new { name = c.Name, arguments = c.ArgumentsJson } }).ToArray();
            if (m.ToolCallId is not null)
                wire["tool_call_id"] = m.ToolCallId;
            return (object)wire;
        }).ToArray();

    public static object[]? ToolsToWire(IReadOnlyList<ToolDefinition>? tools) =>
        tools is { Count: > 0 }
            ? tools.Select(t => t.Strict
                ? (object)new { type = "function", function = new { name = t.Name, description = t.Description, parameters = Schema(t.ParametersJsonSchema), strict = true } }
                : new { type = "function", function = new { name = t.Name, description = t.Description, parameters = Schema(t.ParametersJsonSchema) } }).ToArray()
            : null;

    private static JsonElement Schema(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public sealed record ToolFragment(int Index, string? Id, string? Name, string Arguments);

    // One stream event: its text piece (or null) and any tool-call fragments (id and name arrive once,
    // the arguments in pieces)
    public static (string? Text, IReadOnlyList<ToolFragment> Fragments) ParseEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0 || !choices[0].TryGetProperty("delta", out var delta))
                return (null, []);

            var text = delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString()
                : null;

            var fragments = new List<ToolFragment>();
            if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var index = call.TryGetProperty("index", out var i) && i.TryGetInt32(out var iv) ? iv : 0;
                    var id = call.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
                    string? name = null, arguments = "";
                    if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                    {
                        name = fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                        arguments = fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
                    }
                    fragments.Add(new ToolFragment(index, id, name, arguments));
                }
            }
            return (text, fragments);
        }
        catch (JsonException)
        {
            return (null, []);
        }
    }

    // choices[0].delta.content of one stream event; null when this event carries no text (role, finish, tool call)
    public static string? ParseDelta(string json) => ParseEvent(json).Text;

}
