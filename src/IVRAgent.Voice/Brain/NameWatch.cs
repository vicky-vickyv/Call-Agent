using System.Globalization;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Brain;

// Watches the NAMES the model says about a caller's data (a project, a category, a piece of equipment): a capitalised word inside a sentence that none of the lookups of this call gave
// is a name the model made up or got wrong. It only reports (the log says WATCH): the words of a sentence cannot all be known, so it never replaces speech; the live calls show what it finds.
public static partial class NameWatch
{
    [GeneratedRegex(@"[A-Za-z][A-Za-z'\-]+")]
    private static partial Regex Word();

    // Every word of a lookup's result, lower case: what the data itself says
    public static IEnumerable<string> WordsIn(string json)
    {
        foreach (Match match in Word().Matches(json))
            yield return match.Value.ToLowerInvariant();
    }

    // The names of the months and the days: the lookups give dates as numbers (2026-10-28), so "October" or "Tuesday" said from them is never a made-up name (seen live: every
    // date the agent said was logged as a WATCH warning). From the calendar itself, not a list in the code.
    private static readonly HashSet<string> CalendarWords = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames
        .Concat(CultureInfo.InvariantCulture.DateTimeFormat.DayNames)
        .Where(w => w.Length > 0).Select(w => w.ToLowerInvariant()).ToHashSet();

    // The capitalised words of a sentence, after its first word, that none of the known words gives. ignore: words that are the agent's own (its name, who it speaks for).
    public static IReadOnlyList<string> Unknown(string sentence, IReadOnlySet<string> known, IReadOnlySet<string> ignore)
    {
        var found = new List<string>();
        var words = Word().Matches(sentence);
        for (var i = 1; i < words.Count; i++)
        {
            var word = words[i].Value;
            if (!char.IsUpper(word[0]) || word == "I" || word.StartsWith("I'", StringComparison.Ordinal))
                continue;
            var lower = word.ToLowerInvariant();
            if (known.Contains(lower) || known.Contains(lower.TrimEnd('s')) || known.Contains(lower + "s") || ignore.Contains(lower) || CalendarWords.Contains(lower) || found.Contains(word))
                continue;
            found.Add(word);
        }
        return found;
    }
}
