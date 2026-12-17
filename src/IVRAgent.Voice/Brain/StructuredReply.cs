using System.Text.Json;

namespace IVRAgent.Voice.Brain;

// The structured reply: GPT calls the function "reply" with everything the turn needs (what to say, save, submit, hand off, leave a message,
// end the call); the words in "say" are spoken as they are written and the code does the rest. The data desks (Key 1, Key 4) use the lean mode instead (Flow.ReplyMode).
public sealed record ReplyDetail(string Field, string Value);

// "Look this up": the name of one of the flow's queries and the values the model supplied for its arguments
public sealed record LookupRequest(string Query, IReadOnlyDictionary<string, string> Args);

// What GPT sent in one "reply" call. Read leniently: a missing field is its default, a wrong type is ignored.
public sealed record ReplyArgs(string Say, IReadOnlyList<ReplyDetail> Save, bool Submit, string? HandOff, string? Message, bool EndCall, LookupRequest? Lookup = null)
{
    public const string FunctionName = "reply";

    private const int MaxSaves = 8;

    public static ReplyArgs? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            return new ReplyArgs(
                Text(root, "say") ?? "",
                root.TryGetProperty("save", out var list) ? Saves(list) : [],
                Flag(root, "submit"),
                Target(Text(root, "hand_off")),
                Text(root, "message") is { Length: > 0 } message ? message : null,
                Flag(root, "end_call"),
                root.TryGetProperty("lookup", out var lookup) ? ReadLookup(lookup) : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ── single values, as the streaming parser hands them over (their own JSON) ──

    public static IReadOnlyList<ReplyDetail> ParseSave(string raw) => WithValue(raw, Saves, []);

    public static bool ParseFlag(string raw) => WithValue(raw, v => v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString()?.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) == true), false);

    public static string? ParseTarget(string raw) => WithValue(raw, v => Target(v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null), null);

    public static LookupRequest? ParseLookup(string raw) => WithValue(raw, ReadLookup, null);

    private static LookupRequest? ReadLookup(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || Text(value, "query") is not { Length: > 0 } query)
            return null;
        var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (value.TryGetProperty("args", out var list))
        {
            if (list.ValueKind == JsonValueKind.Object)   // {"organization": "...", "passcode": "..."}
            {
                foreach (var property in list.EnumerateObject().Take(8))
                    if (Text(list, property.Name) is { Length: > 0 } text)
                        args[property.Name] = text;
            }
            else if (list.ValueKind == JsonValueKind.Array)   // [{"name": "company", "value": "..."}]
            {
                foreach (var item in list.EnumerateArray().Take(8))
                    if (item.ValueKind == JsonValueKind.Object && Text(item, "name") is { Length: > 0 } name && Text(item, "value") is { Length: > 0 } text)
                        args[name] = text;
            }
        }
        // the arguments written next to the query instead of in args: {"query": "assets_list", "project": "Harlow Cedar Point"}. Seen live 2026-11-18: the project
        // was dropped and the assets of every project were read out (969 instead of 330).
        foreach (var property in value.EnumerateObject().Take(10))
            if (!property.NameEquals("query") && !property.NameEquals("args") && !args.ContainsKey(property.Name) && Text(value, property.Name) is { Length: > 0 } flat)
                args[property.Name] = flat;
        return new LookupRequest(query, args);
    }

    public static string? ParseMessage(string raw) => WithValue(raw, v => v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 } text ? text : null, null);

    private static T WithValue<T>(string raw, Func<JsonElement, T> read, T fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return read(doc.RootElement);
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static IReadOnlyList<ReplyDetail> Saves(JsonElement list)
    {
        var save = new List<ReplyDetail>();
        if (list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray().Take(MaxSaves))
                if (item.ValueKind == JsonValueKind.Object && Text(item, "field") is { Length: > 0 } field && Text(item, "value") is { Length: > 0 } value)
                    save.Add(new ReplyDetail(field, value));
        return save;
    }

    private static string? Target(string? name) =>
        name is { Length: > 0 } && !name.Equals("null", StringComparison.OrdinalIgnoreCase) && !name.Equals("none", StringComparison.OrdinalIgnoreCase) ? name : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString()?.Trim(),
                JsonValueKind.Number => v.ToString(),
                _ => null,
            }
            : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString()?.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) == true));
}
