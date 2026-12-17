using System.Text;

namespace IVRAgent.Voice.Brain;

// Turns GPT's stream of text pieces into whole sentences, so each can go to the voice as soon as it is
// complete (the caller hears the first sentence while GPT is still writing the next).
//
// A sentence ends at . ! ? followed by a space, or at a line break. Not at:
//   • 3.5, e.g., 9 a.m., U.S.     (the dot is inside a word)
//   • Mr. Dr. Mrs. St. vs. J.     (abbreviations and initials)
//   • the very end of the text so far (the next piece may continue it: "3." then "5")
// A sentence shorter than minChars waits and is joined with the next one, so the voice does not speak a
// lone "Sure." with its own rising tone.
public sealed class SentenceChunker
{
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "st", "vs", "jr", "sr", "prof", "inc", "ltd",
    };

    private readonly StringBuilder _buffer = new();
    private readonly int _minChars;

    public SentenceChunker(int minChars = 12) => _minChars = minChars;

    // The sentences completed by this piece (usually none or one)
    public IReadOnlyList<string> Add(string piece)
    {
        _buffer.Append(piece);
        var sentences = new List<string>();
        while (TryTake(out var sentence))
            sentences.Add(sentence);
        return sentences;
    }

    // Whatever is left when GPT has finished, or null
    public string? Finish()
    {
        var rest = _buffer.ToString().Trim();
        _buffer.Clear();
        return rest.Length == 0 ? null : rest;
    }

    private bool TryTake(out string sentence)
    {
        var text = _buffer.ToString();
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n')
            {
                var line = text[..i].Trim();
                if (line.Length == 0)
                {
                    _buffer.Remove(0, i + 1);
                    return TryTake(out sentence);
                }
                return Take(text, i, out sentence);
            }

            if (c is not ('.' or '!' or '?'))
                continue;
            if (i + 1 >= text.Length)
                break;                                  // cannot tell yet
            if (!char.IsWhiteSpace(text[i + 1]))
                continue;                               // 3.5, e.g., ?!
            if (c == '.' && IsAbbreviation(text, i))
                continue;
            if (text[..(i + 1)].Trim().Length < _minChars)
                continue;                               // too short alone: keep it for the next sentence

            return Take(text, i, out sentence);
        }

        sentence = "";
        return false;
    }

    private bool Take(string text, int lastIndex, out string sentence)
    {
        sentence = text[..(lastIndex + 1)].Trim();
        _buffer.Clear().Append(text[(lastIndex + 1)..]);
        return true;
    }

    private static bool IsAbbreviation(string text, int dotIndex)
    {
        var start = dotIndex;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
            start--;
        var token = text[start..dotIndex].TrimStart('(', '"', '\'');

        if (token.Contains('.'))
            return true;                                // a.m, U.S, e.g
        if (Abbreviations.Contains(token))
            return true;
        return token.Length == 1 && char.IsUpper(token[0]) && token[0] != 'I';   // an initial: "J. Smith"
    }
}
