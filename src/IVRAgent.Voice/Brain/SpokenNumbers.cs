using System.Text;

namespace IVRAgent.Voice.Brain;

// Phone numbers as a caller says them: "nine eight seven, double five, oh one two" -> 9875501 2.
// Flux usually writes digits, but not always, and GPT may pass either form on.
public static class SpokenNumbers
{
    private static readonly Dictionary<string, char> Digits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = '0', ["oh"] = '0', ["o"] = '0',
        ["one"] = '1', ["two"] = '2', ["three"] = '3', ["four"] = '4', ["five"] = '5',
        ["six"] = '6', ["seven"] = '7', ["eight"] = '8', ["nine"] = '9',
    };

    // Digits only (with a leading + when the number starts with "+" or "plus"). Words that are not digits are ignored.
    public static string ToDigits(string spoken)
    {
        var result = new StringBuilder();
        var trimmed = spoken.TrimStart();
        if (trimmed.StartsWith('+') || trimmed.StartsWith("plus ", StringComparison.OrdinalIgnoreCase))
            result.Append('+');

        var tokens = spoken.Split([' ', ',', '-', '.', '(', ')', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i].Trim();
            if (token.Equals("double", StringComparison.OrdinalIgnoreCase) || token.Equals("triple", StringComparison.OrdinalIgnoreCase))
            {
                var repeat = token.Equals("double", StringComparison.OrdinalIgnoreCase) ? 2 : 3;
                if (i + 1 < tokens.Length && SingleDigit(tokens[i + 1]) is { } d)
                {
                    result.Append(d, repeat);
                    i++;
                }
                continue;
            }

            if (SingleDigit(token) is { } word)
                result.Append(word);
            else
                foreach (var ch in token)
                    if (char.IsAsciiDigit(ch))
                        result.Append(ch);
        }
        return result.ToString();
    }

    private static char? SingleDigit(string token)
    {
        if (token.Length == 1 && char.IsAsciiDigit(token[0]))
            return token[0];
        return Digits.TryGetValue(token, out var d) ? d : null;
    }

    // Digits grouped so the voice reads them one by one: "9876543210" -> "9 8 7, 6 5 4, 3 2 1 0". A number with its country code ("+15550107012") is said without it,
    // as the last 10 digits: heard live, "1 5 5, 5 0 1, 0 7 0, 1 2" (the code and groups of three from the front).
    public static string Speakable(string digits)
    {
        var plain = new string(digits.Where(char.IsAsciiDigit).ToArray());
        if (digits.TrimStart().StartsWith('+') && plain.Length > 10)
            plain = plain[^10..];
        var groups = new List<string>();
        for (var i = 0; i < plain.Length;)
        {
            var size = plain.Length - i == 4 ? 4 : Math.Min(3, plain.Length - i);
            groups.Add(string.Join(' ', plain.Substring(i, size).ToCharArray()));
            i += size;
        }
        return string.Join(", ", groups);
    }
}
