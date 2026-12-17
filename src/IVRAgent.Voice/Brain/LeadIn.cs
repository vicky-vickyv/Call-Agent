using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Brain;

// Words that announce an answer without giving it. Seen live: the model asked for rows that were already in its prompt and wrote "... Let me tell you about the
// categories." as its words; the words were spoken as they were (the rows were not handed back) and the caller never heard the categories.
// The last sentence of what the model said starts like a promise and holds no figure: the rows it promised are handed back so it can say them.
public static partial class LeadIn
{
    [GeneratedRegex(@"^\W*(let me|let's|let us|allow me|i'll|i will|i can|i'm going to|i am going to|give me|one moment|one second|just a moment|hold on|here is|here's|here are)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Promise();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceEnd();

    public static bool EndsWith(string? words)
    {
        if (string.IsNullOrWhiteSpace(words))
            return false;
        var last = SentenceEnd().Split(words.Trim()).LastOrDefault(s => !string.IsNullOrWhiteSpace(s));
        return last is not null && Promise().IsMatch(last) && !last.Any(char.IsDigit);
    }
}
