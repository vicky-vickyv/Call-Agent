using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// What a tool's arguments and result look like once they are kept in the call's record: a passcode (any value whose name says it is a secret) is
// hidden, a phone number keeps only its last four digits, typed keys stay hidden, and a long result is cut. Dates, times and request ids are left as
// they are. JSON stays JSON; other text gets the same treatment for its numbers.
public static partial class TraceRedaction
{
    public const int MaxChars = 4000;
    public const string Hidden = "•••";

    public static string? Redact(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
        string result;
        try
        {
            result = JsonNode.Parse(text) is { } node ? Walk(node, null)?.ToJsonString(Output) ?? "null" : MaskText(text);
        }
        catch (JsonException)
        {
            result = MaskText(text);
        }
        return result.Length <= MaxChars ? result : result[..MaxChars] + "…";
    }

    // The result of a lookup in the client's database: what the lookup found stays in that database. The record keeps that it ran and what it came to (ok, verified, how many rows,
    // attempts left), not the rows, nor what the caller was last heard to say, nor the prefetched answers (they are named, with their row counts).
    public static string? RedactLookup(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject obj)
                return Hidden;
            var kept = new JsonObject();
            foreach (var (name, value) in obj)
            {
                switch (value)
                {
                    case JsonArray rows when name == "rows":
                        kept["row_count"] = rows.Count;
                        break;
                    case JsonObject sets when name == "prefetched":
                        kept["prefetched"] = new JsonObject(sets.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)(p.Value is JsonArray a ? a.Count : null))));
                        break;
                    case JsonValue scalar when name is "ok" or "verified" or "found" or "more_rows_exist" or "attempts_left":
                        kept[name] = scalar.DeepClone();
                        break;
                    case JsonValue { } error when name == "error":
                        kept[name] = JsonValue.Create(MaskText(error.ToString()));
                        break;
                }
            }
            return kept.ToJsonString(Output);
        }
        catch (JsonException)
        {
            return Hidden;
        }
    }

    private static readonly JsonSerializerOptions Output = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonNode? Walk(JsonNode? node, string? name)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                    obj[key] = Walk(obj[key]?.DeepClone(), key);
                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    array[i] = Walk(array[i]?.DeepClone(), name);
                return array;
            case JsonValue value when name is not null && SecretName().IsMatch(name):
                return value.GetValueKind() == JsonValueKind.Null ? value : JsonValue.Create(Hidden);
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return JsonValue.Create(MaskText(value.GetValue<string>()));
            default:
                return node;
        }
    }

    // A phone number in running text: +91 98765 43210, (555) 010-7001, 9876543210 (8 to 15 digits). Not a date (2026-11-04) and not part of an id (20261103-190539-d31057-1).
    public static string MaskText(string text)
    {
        var masked = KeypadText.Masked(text);
        return PhoneLike().Replace(masked, m =>
        {
            if (IsoDate().IsMatch(m.Value))
                return m.Value;
            var digits = m.Value.Count(char.IsAsciiDigit);
            var keep = 4;
            var seen = 0;
            return new string(m.Value.Select(c => char.IsAsciiDigit(c) && seen++ < digits - keep ? '*' : c).ToArray());
        });
    }

    [GeneratedRegex(@"pass(code|word)?|\bpin\b|^pin|otp|secret|token|access_?code", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"(?<![\w\-:])\+?\(?\d(?:[ \-().]{0,2}\d){7,14}(?![\w:]|-\w)")]
    private static partial Regex PhoneLike();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex IsoDate();
}
