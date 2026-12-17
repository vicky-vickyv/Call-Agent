using System.Text.Json;

namespace IVRAgent.Voice.Session;

// Twilio Media Streams (wss <Connect><Stream>) messages as pure functions, so the wire format is tested
// without a socket. Camel-case keys.
//
//   Twilio -> us   connected, start (streamSid, callSid, customParameters, mediaFormat), media (base64 mu-law
//                  8 kHz, 20 ms per message), mark (echo of a mark we sent: that audio has been played),
//                  dtmf, stop
//   us -> Twilio   media, mark, clear (drop audio Twilio has queued)
public abstract record StreamEvent;

public sealed record StreamConnected : StreamEvent;

public sealed record StreamStart(
    string StreamSid, string CallSid, IReadOnlyDictionary<string, string> Parameters,
    string? Encoding, int? SampleRate) : StreamEvent;

// TimestampMs: Twilio's own clock for this audio, in milliseconds since the stream started (null when absent)
public sealed record StreamMedia(byte[] Audio, string? Track, long? TimestampMs = null) : StreamEvent;

public sealed record StreamMark(string Name) : StreamEvent;

public sealed record StreamStop(string? Reason) : StreamEvent;

public sealed record StreamDtmf(string Digit) : StreamEvent;

public sealed record StreamUnknown(string? Event) : StreamEvent;

public static class MediaStreamProtocol
{
    // Never throws: anything unreadable comes back as StreamUnknown so one odd frame cannot end a call.
    public static StreamEvent Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new StreamUnknown(null);

            var name = Text(root, "event");
            switch (name)
            {
                case "connected":
                    return new StreamConnected();

                case "start":
                {
                    if (!root.TryGetProperty("start", out var start) || start.ValueKind != JsonValueKind.Object)
                        return new StreamUnknown("start");

                    var parameters = new Dictionary<string, string>();
                    if (start.TryGetProperty("customParameters", out var custom) && custom.ValueKind == JsonValueKind.Object)
                        foreach (var p in custom.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
                            parameters[p.Name] = p.Value.GetString()!;

                    string? encoding = null;
                    int? rate = null;
                    if (start.TryGetProperty("mediaFormat", out var format) && format.ValueKind == JsonValueKind.Object)
                    {
                        encoding = Text(format, "encoding");
                        if (format.TryGetProperty("sampleRate", out var r) && r.TryGetInt32(out var rv))
                            rate = rv;
                    }

                    return new StreamStart(
                        Text(start, "streamSid") ?? Text(root, "streamSid") ?? "",
                        Text(start, "callSid") ?? "", parameters, encoding, rate);
                }

                case "media":
                {
                    if (!root.TryGetProperty("media", out var media) || Text(media, "payload") is not { } payload)
                        return new StreamUnknown("media");
                    return new StreamMedia(Convert.FromBase64String(payload), Text(media, "track"),
                        long.TryParse(Text(media, "timestamp"), out var timestamp) ? timestamp : null);
                }

                case "mark":
                    return root.TryGetProperty("mark", out var mark) && Text(mark, "name") is { } markName
                        ? new StreamMark(markName)
                        : new StreamUnknown("mark");

                case "stop":
                    return new StreamStop(root.TryGetProperty("stop", out var stop) ? Text(stop, "reason") : null);

                case "dtmf":
                    return root.TryGetProperty("dtmf", out var dtmf) && Text(dtmf, "digit") is { } digit
                        ? new StreamDtmf(digit)
                        : new StreamUnknown("dtmf");

                default:
                    return new StreamUnknown(name);
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new StreamUnknown(null);
        }
    }

    public static string Media(string streamSid, ReadOnlySpan<byte> audio) =>
        JsonSerializer.Serialize(new { @event = "media", streamSid, media = new { payload = Convert.ToBase64String(audio) } });

    public static string Mark(string streamSid, string name) =>
        JsonSerializer.Serialize(new { @event = "mark", streamSid, mark = new { name } });

    public static string Clear(string streamSid) =>
        JsonSerializer.Serialize(new { @event = "clear", streamSid });

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
