using System.Text;

namespace IVRAgent.Voice;

// How closely what STT heard matches what was said: the share of words in the longer text that appear,
// in order, in the other one (longest common word sequence). Case, punctuation and spacing are ignored.
// "I'd like to book a demo." vs "i'd like to book the demo" -> 5 of 6 words -> 0.83.
public static class TextCompare
{
    public static double WordMatch(string? said, string? heard)
    {
        var a = Words(said);
        var b = Words(heard);
        if (a.Count == 0 && b.Count == 0)
            return 1;
        if (a.Count == 0 || b.Count == 0)
            return 0;

        var lengths = new int[a.Count + 1, b.Count + 1];
        for (int i = 1; i <= a.Count; i++)
            for (int j = 1; j <= b.Count; j++)
                lengths[i, j] = a[i - 1] == b[j - 1]
                    ? lengths[i - 1, j - 1] + 1
                    : Math.Max(lengths[i - 1, j], lengths[i, j - 1]);

        return Math.Round((double)lengths[a.Count, b.Count] / Math.Max(a.Count, b.Count), 2);
    }

    public static List<string> Words(string? text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var ch in (text ?? "").ToLowerInvariant().Replace('’', '\''))
        {
            if (char.IsLetterOrDigit(ch) || ch == '\'')
                word.Append(ch);
            else if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }
        if (word.Length > 0)
            words.Add(word.ToString());
        return words;
    }
}
