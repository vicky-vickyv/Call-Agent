using System.Globalization;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Engine.Key1;

// A stretch of days the caller named: "last week", "in the last 30 days", "October 2025", "since March".
// Worked out here, not by the model: it does not know what day it is. From is the first day, To the day after the last.
// Said is how it is spoken back, after the word "added".
public sealed record Period(DateTime From, DateTime To, string Said)
{
    private const string Months = "january|february|march|april|may|june|july|august|september|october|november|december";
    private const string Numbers = "one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve";

    public static Period? Read(string words, DateTime today)
    {
        var text = words.ToLowerInvariant();
        today = today.Date;
        var tomorrow = today.AddDays(1);
        Match m = Match.Empty;
        bool Has(string pattern) => (m = Regex.Match(text, pattern)).Success;

        if (Has(@"\btoday\b"))
            return new(today, tomorrow, "today");
        if (Has(@"\byesterday\b"))
            return new(today.AddDays(-1), today, "yesterday");

        // "the last 3 weeks", "past two months"
        if (Has($@"\b(?:last|past|previous) (\d{{1,3}}|{Numbers}) (day|week|month|year)s?\b"))
        {
            var n = int.TryParse(m.Groups[1].Value, out var digits) ? digits : Array.IndexOf(Numbers.Split('|'), m.Groups[1].Value) + 1;
            var unit = m.Groups[2].Value;
            return n == 0 ? null : new(Back(today, unit, n), tomorrow, $"in the last {n} {unit}{(n == 1 ? "" : "s")}");
        }
        // "in the past week" counts back from today; "last week" is the week before this one
        if (Has(@"\b(?:(?:in|over|during|within) the (?:last|past)|past) (week|month|year)\b"))
            return new(Back(today, m.Groups[1].Value, 1), tomorrow, $"in the past {m.Groups[1].Value}");
        if (Has(@"\b(this|last|previous) (week|month|year)\b"))
        {
            var unit = m.Groups[2].Value;
            var start = unit == "week" ? today.AddDays(-(((int)today.DayOfWeek + 6) % 7))   // weeks start on Monday
                : unit == "month" ? new DateTime(today.Year, today.Month, 1) : new DateTime(today.Year, 1, 1);
            return m.Groups[1].Value == "this" ? new(start, tomorrow, $"this {unit}") : new(Back(start, unit, 1), start, $"last {unit}");
        }

        if (Has($@"\bsince ({Months})(?: (20\d\d))?\b"))
        {
            var month = Month(m.Groups[1].Value);
            var year = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : month > today.Month ? today.Year - 1 : today.Year;
            return new(new(year, month, 1), tomorrow, $"since {Name(month)}{(m.Groups[2].Success ? $" {year}" : "")}");
        }
        // a month with its year; a month alone is left to the month filter, which takes that month of any year
        if (Has($@"\b({Months}),?(?: of)? (20\d\d)\b"))
        {
            var from = new DateTime(int.Parse(m.Groups[2].Value), Month(m.Groups[1].Value), 1);
            return new(from, from.AddMonths(1), $"in {Name(from.Month)} {from.Year}");
        }
        if (Has(@"\bsince (20\d\d)\b"))
            return new(new(int.Parse(m.Groups[1].Value), 1, 1), tomorrow, $"since {m.Groups[1].Value}");
        if (Has(@"\b(?:in|during|from|year) (20\d\d)\b"))
        {
            var from = new DateTime(int.Parse(m.Groups[1].Value), 1, 1);
            return new(from, from.AddYears(1), $"in {from.Year}");
        }
        return null;
    }

    // true when the words hold nothing but a date, so nothing else the caller asked for is lost by dropping them
    public static bool IsOnlyADate(string words) =>
        words.Length > 0 && Regex.Replace(words.ToLowerInvariant(),
            $@"\b({Months}|{Numbers}|\d+|today|yesterday|days?|weeks?|months?|years?|dates?|time|period|last|past|previous|this|since|in|the|of|during|over|within|by|added|created)\b|\W", "").Length == 0;

    private static DateTime Back(DateTime from, string unit, int n) =>
        unit switch { "day" => from.AddDays(-n), "week" => from.AddDays(-7 * n), "month" => from.AddMonths(-n), _ => from.AddYears(-n) };

    private static int Month(string name) => Array.IndexOf(Months.Split('|'), name) + 1;
    private static string Name(int month) => CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month);
}
