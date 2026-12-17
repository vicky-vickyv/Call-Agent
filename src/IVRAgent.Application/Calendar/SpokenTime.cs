using System.Text.RegularExpressions;

namespace IVRAgent.Application.Calendar;

// What a caller's own words say about the time of a meeting, for check_slot to compare with what the model sent. The model passes the day and the time it understood; in the
// scripted and live calls of 2026-11-03 it sent no time for "Let's go by fourteen" (two runs of three) and Tuesday 3 November for "Thursday at twelve thirty". Pure.
//   Clock:   "around eleven", "11:30", "half past ten", "4 pm", "fourteen" (14:00), "seventeen thirty". Only a clear hour counts: "this evening", "whenever", day numbers
//            ("November ninth", "the 5th") and counts ("in two days") give none. Without am or pm the part of the day decides (morning: am; afternoon, evening: pm), else an
//            hour of 1 to 7 is pm, 8 to 11 am, 12 noon. When they correct themselves the last time counts.
//   Weekday: the last day of the week they named ("not Wednesday, Thursday" is Thursday)
public static partial class SpokenTime
{
    private static readonly Dictionary<string, int> HourWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12,
        ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20,
        ["twenty one"] = 21, ["twenty two"] = 22, ["twenty three"] = 23,
    };

    private const string Hour = @"(?<h>\d{1,2}|twenty[\s-](?:one|two|three)|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)";
    private const string Minute = @"(?:[:.](?<m>\d{2})|\s+(?<mw>(?:twenty|thirty|forty|fifty)(?:[\s-](?:one|two|three|four|five|six|seven|eight|nine))?|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|o[\s-](?:one|two|three|four|five|six|seven|eight|nine)|hundred|o'?clock)\b)";
    private const string Meridiem = @"\s*(?<ap>a\.?\s?m\b\.?|p\.?\s?m\b\.?)";
    private const string Before = @"(?<at>\b(?:at|around|about|by|from|after|before|till|until|for)\s+(?:around\s+|about\s+)?)";
    private const string NotACount = @"(?!\s+(?:day|days|week|weeks|month|months|minute|minutes|hours|people|of|or)\b)";
    // a run of numbers is a phone number or a passcode, not a time ("five five five, zero one zero")
    private const string Digit = @"(?:zero|oh|one|two|three|four|five|six|seven|eight|nine|\d)";
    private const string NotInARun = @"(?<!\b" + Digit + @"[\s,]+)";
    private const string NoRunAfter = @"(?![\s,]+" + Digit + @"\b)";

    [GeneratedRegex(@"\b(?<q>half|quarter)\s+(?<rel>past|to)\s+" + Hour + @"\b(?:" + Meridiem + ")?", RegexOptions.IgnoreCase)]
    private static partial Regex HalfPast();

    [GeneratedRegex(Before + "?" + NotInARun + @"\b" + Hour + @"\b(?:" + Minute + ")?(?:" + Meridiem + ")?" + NotACount + NoRunAfter, RegexOptions.IgnoreCase)]
    private static partial Regex Clock();

    [GeneratedRegex(@"(?:january|february|march|april|may|june|july|august|september|october|november|december)\s+$", RegexOptions.IgnoreCase)]
    private static partial Regex AfterMonth();

    [GeneratedRegex(@"\b(?:noon|midday)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Noon();

    [GeneratedRegex(@"\b(?<p>morning|afternoon|evening|tonight)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PartWord();

    [GeneratedRegex(@"\b(?<d>monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WeekdayWord();

    // a range of hours ("nine to twelve", "between ten and one", "from two till four") is no one time: the free times inside it are offered instead
    private const string RangeEnd = @"(?:\d{1,2}|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|noon)";
    [GeneratedRegex(@"\bbetween\s+" + Hour + @"\b.{0,20}?\band\s+" + RangeEnd + @"\b|\b" + Hour + @"(?:[:.]\d{2}|\s+thirty)?(?:\s*[ap]\.?\s?m\b\.?)?\s*(?:\bto\b|\btill\b|\buntil\b|-)\s*" + RangeEnd + @"\b", RegexOptions.IgnoreCase)]
    private static partial Regex Range();

    // The clock time in the words, or null when they name no clear hour (or a range of hours). part: the part of the day the model sent, if any
    public static TimeOnly? Read(string? said, string? part)
    {
        if (string.IsNullOrWhiteSpace(said) || Range().IsMatch(said))
            return null;
        part = string.IsNullOrWhiteSpace(part) || part.Equals("any", StringComparison.OrdinalIgnoreCase) ? PartWord().Matches(said).LastOrDefault()?.Groups["p"].Value : part;

        (int At, TimeOnly Time)? last = null;
        void Keep(int at, int hour, int minute, string? meridiem)
        {
            if (hour is < 1 or > 23 || minute is < 0 or > 59)
                return;
            if (last is null || at >= last.Value.At)
                last = (at, new TimeOnly(To24(hour, meridiem, part), minute));
        }

        var halves = HalfPast().Matches(said);
        foreach (Match m in halves)
        {
            var hour = HourOf(m.Groups["h"].Value);
            var minute = m.Groups["q"].Value.Equals("half", StringComparison.OrdinalIgnoreCase) ? 30 : 15;
            if (m.Groups["rel"].Value.Equals("to", StringComparison.OrdinalIgnoreCase))
                (hour, minute) = (hour == 1 ? 12 : hour - 1, 60 - minute);
            Keep(m.Index, hour, minute, m.Groups["ap"].Value);
        }
        foreach (Match m in Clock().Matches(said))
        {
            var word = !char.IsDigit(m.Groups["h"].Value[0]);
            var minuteWord = m.Groups["mw"].Value;
            // a bare digit is a time only when something marks it as one ("at 3", "3 pm", "3:30"), so is a bare "one" ("that one"); a number after a month is a day
            var marked = m.Groups["m"].Success || minuteWord.Length > 0 || m.Groups["ap"].Success || m.Groups["at"].Success;
            if (!marked && (!word || m.Groups["h"].Value.Equals("one", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!m.Groups["at"].Success && AfterMonth().IsMatch(said[..m.Index]))
                continue;
            if (halves.Any(h => m.Index >= h.Index && m.Index < h.Index + h.Length))
                continue;
            var minute = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : MinuteOf(minuteWord);
            Keep(m.Index, HourOf(m.Groups["h"].Value), minute, m.Groups["ap"].Value);
        }
        foreach (Match m in Noon().Matches(said))
            if (last is null || m.Index >= last.Value.At)
                last = (m.Index, new TimeOnly(12, 0));
        return last?.Time;
    }

    // Which of the free times just offered the caller picked: by its time ("nine thirty", "one PM") or its place ("the first one", "the last"), and only on the day they
    // named if they named one. Null when the words pick none of them, or more than one, or name a time or a day that was not offered: the model handles those
    public static SlotChoice? Pick(string? said, IReadOnlyList<SlotChoice> offered)
    {
        if (string.IsNullOrWhiteSpace(said) || offered.Count == 0)
            return null;
        var named = Weekday(said);
        var onDay = named is { } weekday ? offered.Where(o => DateOnly.ParseExact(o.Day, "yyyy-MM-dd").DayOfWeek == weekday).ToList() : offered.ToList();
        if (onDay.Count == 0)
            return null;
        if (Read(said, null) is { } time)
        {
            var at = onDay.Where(o => o.Time == time.ToString("HH:mm")).ToList();
            return at.Count == 1 ? at[0] : null;
        }
        if (Place().Match(said) is { Success: true } place)
        {
            var index = place.Groups["p"].Value.ToLowerInvariant() switch { "first" => 0, "second" => 1, "third" => 2, _ => onDay.Count - 1 };
            return index < onDay.Count ? onDay[index] : null;
        }
        return null;
    }

    // "the first", "first one", "the last one": not "my last name"
    [GeneratedRegex(@"\b(?:the\s+(?<p>first|second|third|last)\b(?!\s+name)|(?<p>first|second|third|last)\s+one\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Place();

    // The last day of the week the words name, or null
    public static DayOfWeek? Weekday(string? said) =>
        WeekdayWord().Matches(said ?? "").LastOrDefault() is { } m ? Enum.Parse<DayOfWeek>(m.Groups["d"].Value, ignoreCase: true) : null;

    // "twenty five" is 25, "o five" is 5, "o'clock" and "hundred" are 0
    private static int MinuteOf(string words)
    {
        var total = 0;
        foreach (var word in Regex.Split(words.ToLowerInvariant(), @"[\s-]+"))
            total += word switch
            {
                "twenty" => 20, "thirty" => 30, "forty" => 40, "fifty" => 50, "ten" => 10, "eleven" => 11, "twelve" => 12, "thirteen" => 13, "fourteen" => 14, "fifteen" => 15,
                "sixteen" => 16, "seventeen" => 17, "eighteen" => 18, "nineteen" => 19, "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5, "six" => 6, "seven" => 7,
                "eight" => 8, "nine" => 9, _ => 0,
            };
        return total;
    }

    private static int HourOf(string text) =>
        HourWords.TryGetValue(Regex.Replace(text.Trim(), @"[\s-]+", " "), out var h) ? h : int.TryParse(text, out var d) ? d : 0;

    private static int To24(int hour, string? meridiem, string? part)
    {
        if (hour >= 13)
            return hour;                                                                                 // the 24-hour clock: "fourteen" is 14:00 whatever the part
        var ap = (meridiem ?? "").Replace(".", "").Replace(" ", "").ToLowerInvariant();
        if (ap == "am")
            return hour == 12 ? 0 : hour;
        if (ap == "pm")
            return hour == 12 ? 12 : hour + 12;
        return (part ?? "").Trim().ToLowerInvariant() switch
        {
            "morning" => hour,
            "afternoon" or "evening" or "tonight" => hour == 12 ? 12 : hour + 12,
            _ => hour == 12 ? 12 : hour <= 7 ? hour + 12 : hour,
        };
    }
}
