using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Speak;

// Deepgram Aura streaming TTS (wss /v1/speak) messages as pure functions. Written against Deepgram's
// streaming text-to-speech reference and ported from the earlier CallAgent project:
//
//   client -> server  {"type":"Speak","text":"…"}  {"type":"Flush"}  {"type":"Close"}
//   server -> client  binary audio frames (raw, no WAV header), {"type":"Flushed","sequence_id":n},
//                     {"type":"Metadata",…}, {"type":"Warning","code":…,"description":…}
//
// Flush makes the server synthesize everything sent so far and answer Flushed after the last audio frame.
public abstract record AuraMessage;

public sealed record AuraFlushed(int SequenceId) : AuraMessage;

public sealed record AuraWarning(string Code, string Description) : AuraMessage;

public sealed record AuraOther(string? Type) : AuraMessage;

public static class AuraProtocol
{
    // Aura's supported combinations: mu-law at 8000 or 16000, linear16 at 8000-48000
    public static bool IsSupported(AudioFormat format) => format.Encoding switch
    {
        AudioEncoding.MuLaw    => format.SampleRate is 8000 or 16000,
        AudioEncoding.Linear16 => format.SampleRate is 8000 or 16000 or 24000 or 32000 or 48000,
        _                      => false,
    };

    public const string FlushMessage = """{"type":"Flush"}""";
    public const string CloseMessage = """{"type":"Close"}""";

    // Relaxed escaping keeps apostrophes and non-ASCII letters readable; it is still valid JSON
    private static readonly JsonSerializerOptions SpeakJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Speak(string text) => JsonSerializer.Serialize(new { type = "Speak", text }, SpeakJson);

    // wss://…/v1/speak?model=…&encoding=…&sample_rate=…  (voice and format are fixed for the connection)
    public static Uri BuildUri(AuraTtsOptions options, AudioFormat format, string? model = null) =>
        new($"{options.StreamUrl.TrimEnd('?')}?model={Uri.EscapeDataString(model ?? options.Model)}&encoding={format.WireName}&sample_rate={format.SampleRate}");

    // Never throws: anything unreadable comes back as AuraOther
    public static AuraMessage Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new AuraOther(null);

            var type = Text(root, "type");
            return type switch
            {
                "Flushed" => new AuraFlushed(root.TryGetProperty("sequence_id", out var s) && s.TryGetInt32(out var id) ? id : 0),
                "Warning" => new AuraWarning(Text(root, "code") ?? "WARNING", Text(root, "description") ?? ""),
                _         => new AuraOther(type),
            };
        }
        catch (JsonException)
        {
            return new AuraOther(null);
        }
    }

    // Text cut into pieces of at most maxChars, at sentence ends where possible, then at spaces
    // (Deepgram rejects a single Speak of more than 2000 characters)
    public static IReadOnlyList<string> SplitForSpeak(string text, int maxChars)
    {
        var pieces = new List<string>();
        var rest = text.Trim();
        while (rest.Length > maxChars)
        {
            var cut = LastBoundary(rest, maxChars);
            pieces.Add(rest[..cut].Trim());
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0)
            pieces.Add(rest);
        return pieces;
    }

    private static int LastBoundary(string text, int maxChars)
    {
        for (int i = maxChars - 1; i > 0; i--)
            if (text[i] is '.' or '?' or '!' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))
                return i + 1;
        for (int i = maxChars; i > 0; i--)
            if (char.IsWhiteSpace(text[i]))
                return i;
        return maxChars;
    }

    private static string? Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

// One thing received from Aura: audio bytes, a text message, or (neither set) a wake-up note the speaker
// puts in its own queue so a waiting reader re-checks its state.
public readonly record struct AuraFrame(byte[]? Audio, string? Text)
{
    public static readonly AuraFrame Wake = new(null, null);
    public bool IsWake => Audio is null && Text is null;
}

// The WebSocket to Deepgram Aura, as an interface so tests can play a scripted Aura without a network.
// Sends are never concurrent (AuraStream sends from one task at a time).
public interface IAuraSocket : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, string apiKey, CancellationToken ct);
    ValueTask SendTextAsync(string json, CancellationToken ct);

    // The next audio frame or text message; null once the connection has closed
    ValueTask<AuraFrame?> ReceiveAsync(CancellationToken ct);

    Task CloseAsync(CancellationToken ct);
}

public interface IAuraSocketFactory
{
    IAuraSocket Create();
}

public sealed class ClientWebSocketAuraSocketFactory : IAuraSocketFactory
{
    public IAuraSocket Create() => new ClientWebSocketAuraSocket();
}

public sealed class ClientWebSocketAuraSocket : IAuraSocket
{
    private readonly ClientWebSocket _socket = new();

    public async Task ConnectAsync(Uri uri, string apiKey, CancellationToken ct)
    {
        _socket.Options.SetRequestHeader("Authorization", $"Token {apiKey}");
        await _socket.ConnectAsync(uri, ct);
    }

    public ValueTask SendTextAsync(string json, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);

    public async ValueTask<AuraFrame?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (_socket.State is WebSocketState.Open or WebSocketState.CloseSent)
        {
            var result = await _socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await CloseAsync(CancellationToken.None);
                return null;
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
                continue;

            return result.MessageType == WebSocketMessageType.Text
                ? new AuraFrame(null, Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length))
                : new AuraFrame(message.ToArray(), null);
        }

        return null;
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // best effort: the peer is already gone
        }
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
