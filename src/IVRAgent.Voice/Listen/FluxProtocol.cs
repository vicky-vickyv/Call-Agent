using System.Globalization;
using System.Text.Json;
using IVRAgent.Voice.Audio;

namespace IVRAgent.Voice.Listen;

// Deepgram Flux (wss /v2/listen) messages as pure functions, so the wire format is tested without a socket.
// Ported from the earlier CallAgent project, where it ran against live calls.
//
//   server -> client  Connected, TurnInfo, Warning (connection stays open), Error (fatal)
//   client -> server  binary audio, {"type":"CloseStream"}
//
// TurnInfo.event: StartOfTurn, Update (about every 0.25 s of audio), EagerEndOfTurn, TurnResumed, EndOfTurn.
// audio_window_start / _end are SECONDS into this connection's audio. Deepgram's schema declares several
// numbers as strings while its examples use numbers, so every number is read either way.

public abstract record FluxMessage;

public sealed record FluxConnected(string? RequestId) : FluxMessage;

// Flux accepted a Configure message; KeytermCount is how many key terms it now holds
public sealed record FluxConfigured(int KeytermCount) : FluxMessage;

public sealed record FluxTurnInfo(
    FluxEvent Event,
    int TurnIndex,
    string Transcript,
    double? WindowStart,
    double? WindowEnd,
    double? Confidence,            // mean of the word confidences (Flux gives no per-turn figure)
    double? EndOfTurnConfidence) : FluxMessage;

// Warning: the connection stays open. Error: fatal, Flux closes the connection.
public sealed record FluxProblem(bool Fatal, string Code, string Description) : FluxMessage;

public sealed record FluxUnknown(string? Type) : FluxMessage;

public enum FluxEvent
{
    Unknown,
    Update,
    StartOfTurn,
    EagerEndOfTurn,
    TurnResumed,
    EndOfTurn,
}

public static class FluxProtocol
{
    public const string CloseStreamMessage = """{"type":"CloseStream"}""";

    // Deepgram takes at most 100 key terms
    public const int MaxKeyterms = 100;

    // wss://…/v2/listen?model=…&encoding=…&sample_rate=…&eot_threshold=…&eot_timeout_ms=…&keyterm=…&keyterm=…
    public static Uri BuildUri(FluxSttOptions options, AudioFormat format) =>
        new($"{options.Url.TrimEnd('?')}?model={Uri.EscapeDataString(options.Model)}" +
            $"&encoding={format.WireName}&sample_rate={format.SampleRate}" +
            $"&eot_threshold={options.EotThreshold.ToString("0.###", CultureInfo.InvariantCulture)}" +
            $"&eot_timeout_ms={options.EotTimeoutMs}" +
            (options.EagerEotThreshold > 0
                ? $"&eager_eot_threshold={Math.Min(options.EagerEotThreshold, options.EotThreshold).ToString("0.###", CultureInfo.InvariantCulture)}"
                : "") +
            string.Concat(Keyterms(options.Keyterms).Select(term => $"&keyterm={Uri.EscapeDataString(term)}")));

    // The key terms to send: the settings' first, then the call's own, trimmed, each once (ignoring case), at most MaxKeyterms
    public static IReadOnlyList<string> Keyterms(params IEnumerable<string>?[] lists) =>
        lists.SelectMany(l => l ?? [])
            .Select(t => t?.Trim() ?? "")
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxKeyterms)
            .ToList();

    // {"type":"Configure","keyterms":[...]}: Flux replaces its whole list with this one (an empty list clears it)
    public static string ConfigureKeytermsMessage(IReadOnlyList<string> terms) =>
        JsonSerializer.Serialize(new { type = "Configure", keyterms = terms });

    // Never throws: anything unreadable comes back as FluxUnknown so one odd frame can't end a call.
    public static FluxMessage Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new FluxUnknown(null);

            var type = GetString(root, "type");
            return type switch
            {
                "Connected" => new FluxConnected(GetString(root, "request_id")),
                "ConfigureSuccess" => new FluxConfigured(root.TryGetProperty("keyterms", out var terms) && terms.ValueKind == JsonValueKind.Array ? terms.GetArrayLength() : 0),
                "ConfigureFailure" => new FluxProblem(false, GetString(root, "code") ?? "CONFIGURE_FAILURE", GetString(root, "description") ?? ""),   // the stream keeps its earlier settings
                "TurnInfo"  => ParseTurnInfo(root),
                "Warning"   => new FluxProblem(false, GetString(root, "code") ?? "WARNING", GetString(root, "description") ?? ""),
                "Error"     => new FluxProblem(true, GetString(root, "code") ?? "ERROR", GetString(root, "description") ?? ""),
                _           => new FluxUnknown(type),
            };
        }
        catch (JsonException)
        {
            return new FluxUnknown(null);
        }
    }

    private static FluxTurnInfo ParseTurnInfo(JsonElement root)
    {
        double confidenceSum = 0;
        int confidenceCount = 0;
        if (root.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array)
        {
            foreach (var word in words.EnumerateArray())
            {
                if (GetDouble(word, "confidence") is { } c)
                {
                    confidenceSum += c;
                    confidenceCount++;
                }
            }
        }

        return new FluxTurnInfo(
            Event:               ParseEvent(GetString(root, "event")),
            TurnIndex:           (int)(GetDouble(root, "turn_index") ?? 0),
            Transcript:          (GetString(root, "transcript") ?? "").Trim(),
            WindowStart:         GetDouble(root, "audio_window_start"),
            WindowEnd:           GetDouble(root, "audio_window_end"),
            Confidence:          confidenceCount > 0 ? Math.Round(confidenceSum / confidenceCount, 4) : null,
            EndOfTurnConfidence: GetDouble(root, "end_of_turn_confidence"));
    }

    private static FluxEvent ParseEvent(string? name) => name switch
    {
        "Update"         => FluxEvent.Update,
        "StartOfTurn"    => FluxEvent.StartOfTurn,
        "EagerEndOfTurn" => FluxEvent.EagerEndOfTurn,
        "TurnResumed"    => FluxEvent.TurnResumed,
        "EndOfTurn"      => FluxEvent.EndOfTurn,
        _                => FluxEvent.Unknown,
    };

    private static string? GetString(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // A number, or a number written as a string
    private static double? GetDouble(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        };
    }
}
