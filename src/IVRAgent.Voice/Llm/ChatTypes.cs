namespace IVRAgent.Voice.Llm;

// One function the model asked to run: its id (echoed back with the result), its name and the arguments as JSON
public sealed record ToolCall(string Id, string Name, string ArgumentsJson);

// A message in the conversation. Besides plain text, an assistant message can carry the tool calls it made,
// and a "tool" message carries the result of one call (ToolCallId says which).
public sealed record ChatMessage(string Role, string Content, IReadOnlyList<ToolCall>? ToolCalls = null, string? ToolCallId = null)
{
    public static ChatMessage System(string text) => new("system", text);
    public static ChatMessage User(string text) => new("user", text);
    public static ChatMessage Assistant(string text) => new("assistant", text);
    public static ChatMessage AssistantCalling(string text, IReadOnlyList<ToolCall> calls) => new("assistant", text, calls);
    public static ChatMessage ToolResult(string callId, string json) => new("tool", json, null, callId);
}

// A function the model may call: ParametersJsonSchema is a JSON Schema object as text
public sealed record ToolDefinition(string Name, string Description, string ParametersJsonSchema, bool Strict = false);

// What the model streams back: text pieces as they are written, and (once, at the end of the stream)
// the tool calls it decided to make
public abstract record ChatDelta;

public sealed record TextDelta(string Text) : ChatDelta;

public sealed record ToolCallsDelta(IReadOnlyList<ToolCall> Calls) : ChatDelta;

// A piece of the arguments of a function call, as it is written (the complete call still arrives as ToolCallsDelta at the
// end). The structured reply uses it to speak the "say" words before the rest of the call has been written.
public sealed record ToolArgumentsDelta(int Index, string Name, string Fragment) : ChatDelta;

// What a request cost: prompt tokens (and how many of them came from the model's cache) and the tokens the model wrote
public sealed record ChatUsage(int Prompt, int Cached, int Completion, string? Model = null);   // Model: the one that answered, as the response names it

// Once, at the end of the stream and before the tool calls: the usage of the request. A consumer that does not care ignores it.
public sealed record UsageDelta(ChatUsage Usage) : ChatDelta;

// What a call needs from the language model: the answer to a conversation, streamed
public interface IChatStreamer
{
    // forceTool: the name of a function the model MUST call (it cannot answer in plain text instead)
    IAsyncEnumerable<ChatDelta> StreamAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string tag,
        CancellationToken ct = default, string? forceTool = null);

    // The model requests go to (null: not known), for the call's history when a response does not name its own
    string? Model => null;

    // Opens the connection to the model before the first real request (a TLS handshake is 0.3 s or more of the caller's wait)
    Task WarmAsync(CancellationToken ct = default) => Task.CompletedTask;
}
