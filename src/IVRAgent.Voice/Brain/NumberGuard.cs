using System.Globalization;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Brain;

// A figure the agent says about a caller's data must be one the lookups gave. Seen live: the rule's example sentence ("You have two projects, with ten pieces of
// equipment and 29 assets in all.") was read out to a company that has one project: the model copied the example's figures instead of the rows'. So every
// figure in the words the MODEL writes, once a lookup has given rows in this call, must be one of the numbers in those rows (digits, or spoken: "twenty-nine").
public static partial class NumberGuard
{
    private static readonly Dictionary<string, int> Units = new()
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17,
        ["eighteen"] = 18, ["nineteen"] = 19,
    };

    private static readonly Dictionary<string, int> Tens = new()
    {
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,
    };

    [GeneratedRegex(@"\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?|[A-Za-z]+|[,;:.!?]")]
    private static partial Regex Token();

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex Figure();

    // The figures in a text, as numbers: digits ("29", "1,200", "42.5") and spoken ("twenty-nine", "one hundred and five", "two thousand").
    // A lone "one" is not a figure ("the one I'm using", "one of them"): it counts only inside a longer number ("twenty-one", "one hundred").
    public static IReadOnlyList<decimal> NumbersIn(string text)
    {
        var found = new List<decimal>();
        decimal total = 0, current = 0;
        var inNumber = false;
        var lastWasUnit = false;        // the last word was a unit or a teen: another unit starts a new figure ("three eight" is 3 and 8)
        var loneOne = false;            // the number so far is just "one"

        void Flush()
        {
            if (inNumber && !(loneOne && total == 0 && current == 1))
                found.Add(total + current);
            total = current = 0;
            inNumber = lastWasUnit = loneOne = false;
        }

        var tokens = Token().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!char.IsLetterOrDigit(token[0]))
            {
                Flush();   // a comma or a full stop ends a figure: seen live, "four thirty, five, or five thirty" was read as 35 and the free times were not said
                continue;
            }
            if (char.IsAsciiDigit(token[0]))
            {
                Flush();
                if (decimal.TryParse(token.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var digits))
                    found.Add(digits);
                continue;
            }

            if (Units.TryGetValue(token, out var unit))
            {
                if (lastWasUnit)
                    Flush();
                loneOne = !inNumber && unit == 1;
                current += unit;
                inNumber = true;
                lastWasUnit = true;
            }
            else if (Tens.TryGetValue(token, out var tens))
            {
                // after a hundred or a thousand the number goes on ("two thousand twenty"); after a unit it is a new one
                if (inNumber && !lastWasUnit && (total > 0 || (current > 0 && current % 100 == 0)))
                    current += tens;
                else
                {
                    Flush();
                    current = tens;
                }
                inNumber = true;
                lastWasUnit = false;
            }
            else if (token == "hundred" && inNumber)
            {
                current = (current == 0 ? 1 : current) * 100;
                lastWasUnit = false;
                loneOne = false;
            }
            else if (token == "thousand" && inNumber)
            {
                total += (current == 0 ? 1 : current) * 1000;
                current = 0;
                lastWasUnit = false;
                loneOne = false;
            }
            else if (token == "and" && inNumber && i + 1 < tokens.Count && (Units.ContainsKey(tokens[i + 1]) || Tens.ContainsKey(tokens[i + 1])))
            {
                // "one hundred and five"
            }
            else
            {
                Flush();
            }
        }
        Flush();
        return found;
    }

    // The figures a lookup result gives: every number in its text (the rows, the counts)
    public static IEnumerable<decimal> FactsIn(string json)
    {
        foreach (Match match in Figure().Matches(json))
            if (decimal.TryParse(match.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
                yield return value;
    }

    // The figures of a sentence that none of the facts gives (a fact within half a unit counts: 42 for 42.5). now: today, for the dates the agent works out (WithoutDates)
    public static IReadOnlyList<decimal> Unsupported(string sentence, IReadOnlyCollection<decimal> facts, DateTime? now = null) =>
        NumbersIn(WithoutDates(sentence, now ?? DateTime.UtcNow)).Where(n => !facts.Any(f => Math.Abs(f - n) <= 0.5m)).Distinct().ToList();

    // A date in the coming weeks is the agent's own reckoning from today's date ("tomorrow is Tuesday 1 December"), not a figure of the caller's data: it is left out of
    // the check when it is a real date from yesterday to 3 months ahead and the weekday said with it is that date's. A date in the past (a project's start) is still
    // checked against the lookups, and a wrong weekday is too. Seen live: "Tomorrow is Tuesday 1 December." was replaced by "Sorry, I can't confirm that figure".
    public static string WithoutDates(string sentence, DateTime now) =>
        DateText().Replace(sentence, m => IsComingDate(m, now) ? " " : m.Value);

    private static readonly string[] Months = ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    private static bool IsComingDate(Match m, DateTime now)
    {
        var month = Array.IndexOf(Months, (m.Groups["m1"].Success ? m.Groups["m1"].Value : m.Groups["m2"].Value).ToLowerInvariant()) + 1;
        var day = int.Parse(m.Groups["d1"].Success ? m.Groups["d1"].Value : m.Groups["d2"].Value, CultureInfo.InvariantCulture);
        var today = DateOnly.FromDateTime(now);
        var years = m.Groups["y"].Success ? [int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture)] : new[] { today.Year - 1, today.Year, today.Year + 1 };
        foreach (var year in years)
        {
            if (month < 1 || day < 1 || day > DateTime.DaysInMonth(year, month))
                continue;
            var date = new DateOnly(year, month, day);
            var ahead = date.DayNumber - today.DayNumber;
            if (ahead is < -1 or > 92)
                continue;
            return !m.Groups["wd"].Success || date.DayOfWeek.ToString().Equals(m.Groups["wd"].Value, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    [GeneratedRegex(@"\b(?:(?<wd>monday|tuesday|wednesday|thursday|friday|saturday|sunday),?\s+)?(?:(?:the\s+)?(?<d1>\d{1,2})(?:st|nd|rd|th)?\s+(?:of\s+)?(?<m1>january|february|march|april|may|june|july|august|september|october|november|december)|(?<m2>january|february|march|april|may|june|july|august|september|october|november|december)\s+(?:the\s+)?(?<d2>\d{1,2})(?:st|nd|rd|th)?)(?:,?\s+(?<y>\d{4}))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex DateText();
}
