using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Knowledge;

// Fills a line of text from the columns of ONE row: the template is data (a flow file writes it), this only fills it in.
//
//   "{name}: {about}[ Phone: {phone}.][ Email: {email}.]"
//
//   {column}   the value of that column of the row (case does not matter); nothing when it is empty
//   [ ... ]    an optional part: shown only when EVERY {column} inside it has a value, so an empty phone leaves no "Phone: ." behind
public static partial class TextTemplate
{
    [GeneratedRegex(@"\[([^\[\]]*)\]")]
    private static partial Regex Optional();

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static string Render(string template, IReadOnlyDictionary<string, string?> row)
    {
        var indent = new string((template ?? "").TakeWhile(c => c == ' ').ToArray());   // a line's own indentation is kept
        var withOptional = Optional().Replace(template ?? "", m =>
        {
            var inner = m.Groups[1].Value;
            return Placeholder().Matches(inner).All(p => Has(row, p.Groups[1].Value)) ? inner : "";
        });
        var filled = Placeholder().Replace(withOptional, m => Value(row, m.Groups[1].Value));
        var text = Spaces().Replace(filled, " ").Trim();
        return text.Length == 0 ? "" : indent + text;
    }

    // The {columns} a template needs: the ones outside [ optional parts ]
    public static IReadOnlyList<string> RequiredColumns(string template) => Columns(Optional().Replace(template ?? "", ""));

    // The {columns} a template uses
    public static IReadOnlyList<string> Columns(string template) =>
        Placeholder().Matches(template ?? "").Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static bool Has(IReadOnlyDictionary<string, string?> row, string column) => !string.IsNullOrWhiteSpace(Value(row, column));

    private static string Value(IReadOnlyDictionary<string, string?> row, string column)
    {
        if (row.TryGetValue(column, out var value))
            return value?.Trim() ?? "";
        foreach (var (key, v) in row)
            if (key.Equals(column, StringComparison.OrdinalIgnoreCase))
                return v?.Trim() ?? "";
        return "";
    }
}
