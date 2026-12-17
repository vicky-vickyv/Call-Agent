using System.Text.RegularExpressions;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Voice.Brain;

public sealed record GroundingVerdict(bool Ok, string? Reason)
{
    public static readonly GroundingVerdict Fine = new(true, null);
}

// "Did the caller actually say this?" GPT sometimes fills a detail with its own question ("when would you like to see
// the demo?") or with a guess. A saved value must be backed by what the caller said in their last two turns:
//
//   phone   the digits must be in the digits the caller said (numbers said in words count: "five five five ...")
//   email   the address, spelled the way people say it (john dot smith at example dot com), must be in their words
//   text    most of the value's meaningful words must be among theirs (a number said as a word counts as the digit,
//           and "call", "calls" and "calling" count as the same word), and EVERY number in it must be one they said
//           ("Tuesday 9 AM" is refused when they said "Tuesday morning"); a value that ends with "?" is a question
//
// This is a check in code, not a request to GPT. It cannot prove a value is right, only that it is not made up: a
// paraphrase that keeps the caller's words passes, an invented time, name or number does not.
public static partial class Grounding
{
    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "but", "so", "to", "of", "in", "on", "at", "for", "with", "from", "by", "as", "into",
        "is", "are", "was", "were", "be", "been", "i", "me", "my", "mine", "we", "our", "us", "you", "your", "it", "its",
        "this", "that", "these", "those", "there", "here", "not", "no", "yes", "do", "does", "did", "will", "would", "can", "could",
        "please", "thanks", "thank", "hi", "hello", "um", "uh", "just", "also", "very", "about", "some", "any", "have", "has", "had",
    };

    private static readonly Dictionary<string, string> NumberWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = "0", ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5", ["six"] = "6",
        ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["ten"] = "10", ["eleven"] = "11", ["twelve"] = "12",
        ["thirteen"] = "13", ["fourteen"] = "14", ["fifteen"] = "15", ["sixteen"] = "16", ["seventeen"] = "17",
        ["eighteen"] = "18", ["nineteen"] = "19", ["twenty"] = "20", ["thirty"] = "30", ["forty"] = "40", ["fifty"] = "50",
        ["sixty"] = "60", ["seventy"] = "70", ["eighty"] = "80", ["ninety"] = "90",
    };

    // callerWords: what the caller said in their last two turns, joined
    public static GroundingVerdict Check(FlowField field, string value, string callerWords)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
            return GroundingVerdict.Fine;   // an empty value is refused elsewhere, with its own message
        if (text.EndsWith('?'))
            return Refuse(field, Policy.Policy.Current.Text("groundingQuestion"));

        switch ((field.Kind ?? "text").ToLowerInvariant())
        {
            case "phone":
            {
                var wanted = Digits(text);
                return wanted.Length == 0 || Digits(callerWords).Contains(wanted, StringComparison.Ordinal)
                    ? GroundingVerdict.Fine
                    : Refuse(field, Policy.Policy.Current.Text("groundingDigits"));
            }

            case "email":
            {
                var wanted = Squash(text);
                return Squash(callerWords).Contains(wanted, StringComparison.Ordinal)
                    ? GroundingVerdict.Fine
                    : Refuse(field, Policy.Policy.Current.Text("groundingEmail"));
            }

            default:
            {
                // keys typed on the keypad are digits for a number or a passcode, never words: seen live and in the scripted calls, a "2" pressed when the company was asked
                // became the company (the instruction alone held in one run of three)
                var spoken = TypedEntry().Replace(callerWords, " ");
                if (Supports(text, spoken))
                    return GroundingVerdict.Fine;
                return Refuse(field, Policy.Policy.Current.Text(spoken.Length != callerWords.Length && Supports(text, callerWords) ? "groundingKeypad" : "groundingText"));
            }
        }
    }

    private static GroundingVerdict Refuse(FlowField field, string why) =>
        new(false, Policy.Policy.Current.Text("groundingRefusal", ("why", why), ("label", field.Label)));

    private static string Digits(string spoken) => new(SpokenNumbers.ToDigits(spoken).Where(char.IsAsciiDigit).ToArray());

    // "john dot smith at example dot com" and "john.smith@example.com" become the same string
    private static string Squash(string spoken) =>
        spoken.ToLowerInvariant().Replace(" at ", "@").Replace(" dot ", ".").Replace(" ", "").Replace(",", "");

    // At least half of the value's meaningful words (a third of a long one) are among the caller's
    private static bool Supports(string value, string callerWords)
    {
        var wanted = Words(value).Where(w => !Stopwords.Contains(w)).Distinct().ToList();
        if (wanted.Count == 0)
            wanted = Words(value).Distinct().ToList();   // all small words: judge by those
        if (wanted.Count == 0)
            return true;

        var said = Words(callerWords).ToList();
        if (wanted.Any(w => w.All(char.IsAsciiDigit) && !said.Contains(w)))
            return false;   // a number cannot be paraphrased: a time, a date or a count that nobody said is made up
        var matched = wanted.Count(w => said.Any(s => Similar(w, s)));
        var needed = Math.Max(1, (int)Math.Ceiling(wanted.Count * (wanted.Count <= 4 ? 0.5 : 0.35)));
        return matched >= needed;
    }

    // Letters and digits as separate words, in lower case, number words as digits: "5pm" is "5" and "pm", "five" is "5",
    // "twenty five" is "25"
    private static IEnumerable<string> Words(string text)
    {
        var tokens = WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = NumberWords.TryGetValue(tokens[i], out var digit) ? digit : tokens[i];
            if (digit is { Length: 2 } && digit[1] == '0' && i + 1 < tokens.Count
                && NumberWords.TryGetValue(tokens[i + 1], out var unit) && unit.Length == 1 && unit != "0")
            {
                token = $"{digit[0]}{unit}";   // a tens word and a unit word: twenty five
                i++;
            }
            yield return token;
        }
    }

    [GeneratedRegex(@"\d+|\p{L}+")]
    private static partial Regex WordPattern();

    // "[keypad] 1234": an entry typed on the phone keypad (KeypadText)
    [GeneratedRegex(@"\[keypad\]\s*[0-9*#•]*")]
    private static partial Regex TypedEntry();

    // The same word or the same stem: call / calls / calling, automate / automation
    private static bool Similar(string a, string b)
    {
        if (a == b)
            return true;
        if (a.Length < 4 || b.Length < 4)
            return false;
        if (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))
            return true;
        var common = 0;
        while (common < a.Length && common < b.Length && a[common] == b[common])
            common++;
        return common >= 5;
    }
}
