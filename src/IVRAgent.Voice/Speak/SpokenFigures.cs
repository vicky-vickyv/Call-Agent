using System.Globalization;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Speak;

// Counts as words, for the voice only: "2525 pieces" -> "two thousand five hundred twenty-five pieces". Heard on live calls: the voice read 2525 as "twenty five twenty five",
// 13662 as "one three six six two" and 911 as "nine one one". The transcript, the call record and the figure check keep the digits.
// Left as they are: a number that names something (after a word of AuraTtsOptions.NumberNames, "quote 2977", or after a name or a code, "HVAC 1200"), a year, a decimal, a
// percent, an amount of money, anything joined to letters, a slash or a hyphen, and a number with a leading zero.
public static partial class SpokenFigures
{
    [GeneratedRegex(@"(?<![\w.,#/:$\-])(?:\d{1,3}(?:,\d{3})+|[1-9]\d{2,5})(?![\w%/\-]|[.,:]\d)")]
    private static partial Regex Figures();

    [GeneratedRegex(@"^(january|february|march|april|may|june|july|august|september|october|november|december|in|since|until|till|by|from|year)$", RegexOptions.IgnoreCase)]
    private static partial Regex BeforeAYear();

    // Everything the voice is given goes through here (AuraStream). The transcript, the call record and the figure check keep the text as written.
    // Checked on 30 Nov by voicing every reply of the dev logs and transcribing it back (reports/TTS_CHECK_2026-11-30.md): the faults below were heard there.
    public static string ForSpeech(string text, bool figuresAsWords, IReadOnlyCollection<string> numberNames)
    {
        var t = LeadingZeros().Replace(ShortForms().Replace(JoinedDigits().Replace(text, "$1 $2"), m => Expanded[m.Groups[1].Value.ToLowerInvariant()]), "$1 oh $2");
        if (figuresAsWords)
            t = ForVoice(t, numberNames);
        return DayOfMonth().Replace(CapitalsAsWords(t), m => m.Groups[1].Value + " " + m.Groups[2].Value + Suffix(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)));
    }

    // "Hut8" -> "Hut 8": heard as "put eight", "puttate"
    [GeneratedRegex(@"\b([A-Za-z]{2,})(\d+)\b")]
    private static partial Regex JoinedDigits();

    // "RTU-03", "HVAC 01" -> "RTU oh 3": the zero of a code was never said ("RTU three")
    [GeneratedRegex(@"\b([A-Z][A-Z0-9]+)[- ]0([1-9])\b")]
    private static partial Regex LeadingZeros();

    // a company's short form, written out: "Acme Ltd" was heard as "Acme Litzed"
    [GeneratedRegex(@"\b(Ltd|Pvt|Corp)\b\.?")]
    private static partial Regex ShortForms();

    private static readonly Dictionary<string, string> Expanded = new() { ["ltd"] = "Limited", ["pvt"] = "Private", ["corp"] = "Corporation" };

    // "November 9, 2026", "October 28" -> "November 9th, 2026": a day after its month without "th" was sometimes said as a plain number ("November nine", "May one")
    [GeneratedRegex(@"\b(January|February|March|April|May|June|July|August|September|October|November|December) ([1-9]|[12]\d|3[01])\b(?!st|nd|rd|th|:|\.\d)")]
    private static partial Regex DayOfMonth();

    private static string Suffix(int day) => day is 11 or 12 or 13 ? "th" : (day % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };

    // A word in capitals of 4 letters or more that can be said as a word is given to the voice as one ("POWERBOX" -> "Powerbox"); one that cannot ("HVAC", "MCCB",
    // "IMSBXX") and a short one ("UPS", "KVA") stay in capitals, so they are spelled. The client's data keeps equipment names in capitals.
    public static string CapitalsAsWords(string text) => Capitals().Replace(text, m => SaidAsWord(m.Value) ? m.Value[0] + m.Value[1..].ToLowerInvariant() : m.Value);

    [GeneratedRegex(@"\b[A-Z]{4,}\b")]
    private static partial Regex Capitals();

    private static readonly HashSet<string> Onsets = ["bl", "br", "ch", "cl", "cr", "dr", "fl", "fr", "gl", "gr", "kn", "ph", "pl", "pr", "qu", "sc", "sh", "sk", "sl", "sm", "sn", "sp", "st", "sw", "th", "tr", "tw", "wh", "wr"];

    private static bool SaidAsWord(string word)
    {
        static bool Vowel(char c) => "aeiouy".Contains(c);
        var w = word.ToLowerInvariant();
        if (!w.Any(Vowel))
            return false;
        var start = w.TakeWhile(c => !Vowel(c)).Count();
        if (start > 2 || (start == 2 && !Onsets.Contains(w[..2])))
            return false;   // "HVAC", "MCCB"
        int run = 0, longest = 0;
        foreach (var c in w)
            longest = Math.Max(longest, run = Vowel(c) ? 0 : run + 1);
        return longest <= (w.Length == 4 ? 2 : 3);   // "IMSB", "IMSBXX"
    }

    public static string ForVoice(string text, IReadOnlyCollection<string> numberNames) => Figures().Replace(text, match =>
    {
        if (!long.TryParse(match.Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value) || value > 999_999_999)
            return match.Value;
        if (!match.Value.Contains(',') && NamesSomething(text[..match.Index], match.Value.Length == 4 && value is >= 1900 and <= 2099, numberNames))
            // a 4-digit number a word names ("Quote 2976") as the pairs people say: the voice read it two ways, "two thousand nine hundred seventy six" or "twenty nine seventy six"
            return value is >= 1000 and <= 9999 && AfterNumberName(text[..match.Index], numberNames) ? Pairs(value) : match.Value;
        return Words(value);
    });

    private static bool AfterNumberName(string before, IReadOnlyCollection<string> numberNames)
    {
        var trimmed = before.TrimEnd();
        var previous = trimmed[(trimmed.LastIndexOf(' ') + 1)..].TrimStart('(', '"', '\'');
        return previous.Length > 0 && numberNames.Contains(previous, StringComparer.OrdinalIgnoreCase);
    }

    // 2976 -> "twenty-nine seventy-six", 2905 -> "twenty-nine oh five", 2900 -> "twenty-nine hundred"
    public static string Pairs(long value) => (value / 100, value % 100) switch
    {
        (var high, 0) => $"{Words(high)} hundred",
        (var high, < 10 and var low) => $"{Words(high)} oh {Words(low)}",
        (var high, var low) => $"{Words(high)} {Words(low)}",
    };

    private static bool NamesSomething(string before, bool mayBeYear, IReadOnlyCollection<string> numberNames)
    {
        var trimmed = before.TrimEnd();
        var start = trimmed.LastIndexOf(' ') + 1;
        var previous = trimmed[start..].TrimStart('(', '"', '\'');
        if (previous.Length == 0)
            return false;
        if (mayBeYear && (BeforeAYear().IsMatch(previous) || (previous.Length > 1 && previous[^1] == ',' && char.IsAsciiDigit(previous[^2]))))
            return true;
        if (!char.IsLetterOrDigit(previous[^1]))
            return false;   // punctuation in between: "Riverbend: 183 pieces"
        if (numberNames.Contains(previous, StringComparer.OrdinalIgnoreCase))
            return true;
        if (!char.IsAsciiLetterUpper(previous[0]))
            return previous.Any(char.IsAsciiDigit);
        var earlier = trimmed[..start].TrimEnd();
        var startsSentence = earlier.Length == 0 || earlier[^1] is '.' or '!' or '?';
        return !startsSentence || previous.Skip(1).Any(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c));   // a name or a code
    }

    private static readonly string[] Small =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    public static string Words(long value) => value switch
    {
        < 20 => Small[value],
        < 100 => Tens[value / 10] + (value % 10 == 0 ? "" : "-" + Small[value % 10]),
        < 1_000 => $"{Small[value / 100]} hundred{Rest(value % 100)}",
        < 1_000_000 => $"{Words(value / 1_000)} thousand{Rest(value % 1_000)}",
        _ => $"{Words(value / 1_000_000)} million{Rest(value % 1_000_000)}",
    };

    private static string Rest(long value) => value == 0 ? "" : " " + Words(value);
}
