using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Brain;

// The caller's word and the name the data uses for it. A caller says "UPS" where the data says "Uninterrupted Power Supply", "the transfer switches" for "Automatic Transfer Switch",
// and the recogniser hears "bit form" for "Bitfarms". The names are the caller's OWN (a list query of the flow: their projects, their categories): nothing else is ever compared, so no
// word can be taken for a name that is not theirs. In order: the same name, the name of which it is the short form (initials) or which is also called that (the flow's own list), a part of
// it in whole words, a part of a word, the closest in spelling. A close one is only TAKEN when one name is clearly the closest; else it is Unsure and the caller is asked.
public static partial class NameMatch
{
    public enum How { None, Same, Short, Called, Part, Fragment, Sounds, Unsure }

    // Names: what was found (Unsure: the few it may be, closest first)
    public sealed record Match(How How, IReadOnlyList<string> Names)
    {
        public static readonly Match Nothing = new(How.None, []);
        public bool Taken => How is not (How.None or How.Unsure);
    }

    // How alike two names must be (1: the same letters) to be taken, and to be asked about; the closest must be this much closer than the next
    private const double Take = 0.72, AskFrom = 0.55, Clear = 0.08;

    // head: the words must include the LAST word of the name (what it IS: the "switch" of "Automatic Transfer Switch"), for words that may as well be part of a longer name ("power", "air")
    // generic: words that say nothing of the kind ("units", "equipment"), left out when the words with them find nothing
    public static Match Find(string said, IReadOnlyList<string> names, IReadOnlyDictionary<string, List<string>>? alsoCalled = null, IReadOnlyCollection<string>? generic = null, bool head = false)
    {
        var all = Tokens(said);
        var kept = all.Where(t => generic?.Any(g => Stem(g).Equals(Stem(t), StringComparison.OrdinalIgnoreCase)) != true).ToList();
        if (head && kept.Count == 0)
            return Match.Nothing;   // "units" is part of many names and says none of them
        var match = FindOnce(said, names, alsoCalled, head);
        if (match.Taken)
            return match;
        if (kept.Count == 0 || kept.Count == all.Count)
            return match;
        var without = FindOnce(string.Join(' ', kept), names, alsoCalled, head);
        return without.Taken || match.How == How.None ? without : match;
    }

    private static Match FindOnce(string said, IReadOnlyList<string> names, IReadOnlyDictionary<string, List<string>>? alsoCalled, bool head)
    {
        var words = Tokens(said);
        if (words.Count == 0 || names.Count == 0)
            return Match.Nothing;

        var key = Key(said);
        if (names.Where(n => Key(n) == key).ToList() is { Count: > 0 } same)
            return new Match(How.Same, Twins(same, names));

        var called = names.Where(n => alsoCalled?.FirstOrDefault(a => a.Key.Equals(n, StringComparison.OrdinalIgnoreCase)).Value?.Any(c => Key(c) == key) == true).ToList();
        var initials = string.Concat(words);   // "UPS", "U P S"
        if (initials.Length > 1 && char.ToLowerInvariant(initials[^1]) == 's' && initials.Length > 2 && !names.Any(n => IsShortFor(initials, n)))
            initials = initials[..^1];         // "PDUs"
        var shorts = initials.Length is >= 2 and <= 6 && (words.Count == 1 || words.All(w => w.Length == 1)) && initials.All(char.IsAsciiLetter)
            ? names.Where(n => IsShortFor(initials, n)).ToList() : [];
        var parts = names.Where(n => IsPart(words, n, head)).ToList();
        if (shorts.Count + called.Count > 0)
            return new Match(shorts.Count > 0 ? How.Short : How.Called, Twins(names.Where(n => shorts.Contains(n) || called.Contains(n) || parts.Contains(n)).ToList(), names));
        if (parts.Count > 0)
            return new Match(How.Part, Twins(parts, names));
        if (!head && names.Where(n => Windows(Tokens(n), words.Count).Contains(key)).ToList() is { Count: > 0 } joined)
            return new Match(How.Part, joined);   // "river bend", "hut 8"
        if (!head && names.Where(n => words.All(w => Stem(w) is { Length: > 3 } stem && n.Contains(stem, StringComparison.OrdinalIgnoreCase))).ToList() is { Count: > 0 } fragments)
            return new Match(How.Fragment, fragments);

        var near = Near(said, names, head);
        if (near.Count == 0)
            return Match.Nothing;
        var twins = Twins([near[0].Name], names);
        var next = near.FirstOrDefault(n => !twins.Contains(n.Name));
        // a word that may be any text (head) is only taken for a kind when it is hardly different
        if (near[0].Likeness >= (head ? 0.85 : Take) && (next.Name is null || near[0].Likeness - next.Likeness >= Clear))
            return new Match(How.Sounds, twins);
        return head ? Match.Nothing : new Match(How.Unsure, near.Take(3).Select(n => n.Name).ToList());
    }

    // The names closest to what was said, word by word ("librt condenser" -> "Condenser Unit Vertiv Liebert"), for "did you mean"
    public static IReadOnlyList<string> Closest(string said, IReadOnlyList<string> names, int max)
    {
        var words = Tokens(said).Where(w => w.Length > 2).ToList();
        if (words.Count == 0)
            return [];
        return names.Select(n => (Name: n, Likeness: words.Average(w => Tokens(n).Select(t => Likeness(Stem(w), Stem(t))).DefaultIfEmpty(0).Max())))
            .Where(n => n.Likeness >= 0.74).OrderByDescending(n => n.Likeness).ThenBy(n => n.Name.Length).Take(max).Select(n => n.Name).ToList();
    }

    // The parts of a name a caller may say on its own (FlowQuery.KeytermsParts): what is in brackets, and each word of 4 letters or more that is not a common word
    public static IEnumerable<string> Parts(string name, IReadOnlyCollection<string> generic)
    {
        foreach (System.Text.RegularExpressions.Match bracket in Brackets().Matches(name))
            if (bracket.Value.Trim('(', ')', ' ') is { Length: > 0 } inside)
                yield return inside;
        foreach (var word in Tokens(WithoutBrackets(name)))
            if (word.Length >= 4 && word.Any(char.IsLetter) && !generic.Contains(word, StringComparer.OrdinalIgnoreCase))
                yield return word;
    }

    // Every name is said to the recogniser with its short form, when that can be one ("Automatic Transfer Switch" -> "ATS")
    public static string? ShortForm(string name)
    {
        var initials = string.Concat(Tokens(WithoutBrackets(name)).Select(w => char.ToUpperInvariant(w[0])));
        return initials.Length is >= 3 and <= 5 && initials.All(char.IsAsciiLetter) ? initials : null;
    }

    private static bool IsShortFor(string initials, string name)
    {
        var words = Tokens(WithoutBrackets(name));
        return words.Count == initials.Length && words.Select((w, i) => char.ToLowerInvariant(w[0]) == char.ToLowerInvariant(initials[i])).All(x => x);
    }

    private static bool IsPart(List<string> words, string name, bool head)
    {
        var all = Tokens(name);
        return words.All(w => all.Any(n => SameWord(w, n))) && (!head || words.Any(w => SameWord(w, Tokens(WithoutBrackets(name))[^1])));   // what it is, not its "(LV)"
    }

    private static bool SameWord(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase) || Stem(a).Equals(Stem(b), StringComparison.OrdinalIgnoreCase);

    private static string Stem(string word) => BrainTools.WordStem(word);

    // A name spelled in two ways is one thing to a caller: as many words, each the same or with the same beginning ("Uninterrupted Power Supply", "Uninterruptible Power Supply")
    private static IReadOnlyList<string> Twins(IReadOnlyList<string> found, IReadOnlyList<string> names) =>
        names.Where(n => found.Contains(n) || found.Any(f => AreTwins(f, n))).ToList();

    private static bool AreTwins(string a, string b)
    {
        var (x, y) = (Tokens(a), Tokens(b));
        return x.Count == y.Count && x.Zip(y).All(p => SameWord(p.First, p.Second)
            || (p.First.Length > 7 && p.Second.Length > 7 && p.First[..8].Equals(p.Second[..8], StringComparison.OrdinalIgnoreCase) && Likeness(p.First, p.Second) >= 0.7));
    }

    private static List<(string Name, double Likeness)> Near(string said, IReadOnlyList<string> names, bool whole)
    {
        var key = Key(said);
        if (key.Length < 5)
            return [];   // too short to be told apart by its letters
        var digits = Digits(key);
        var count = Tokens(said).Count;
        return names.Select(n => (Name: n, Likeness: Windows(Tokens(n), whole ? 0 : count).Where(w => digits.Length == 0 || Digits(w) == digits).Select(w => Likeness(key, w)).DefaultIfEmpty(0).Max()))
            .Where(n => n.Likeness >= AskFrom).OrderByDescending(n => n.Likeness).ToList();
    }

    // Every run of the name's words that could be what was said: as many words, or one fewer or more ("bit form" for one word)
    private static IEnumerable<string> Windows(List<string> name, int count)
    {
        yield return string.Concat(name).ToLowerInvariant();
        if (count == 0)
            yield break;   // only the whole name
        for (var size = Math.Max(1, count - 1); size <= Math.Min(name.Count, count + 1); size++)
            for (var i = 0; i + size <= name.Count; i++)
                yield return string.Concat(name.Skip(i).Take(size)).ToLowerInvariant();
    }

    // 1: the same letters. Letters that sound alike count as the same.
    public static double Likeness(string a, string b)
    {
        double Of(string x, string y) => x.Length == 0 || y.Length == 0 ? 0 : 1 - (double)Distance(x, y) / Math.Max(x.Length, y.Length);
        var (p, q) = (a.ToLowerInvariant(), b.ToLowerInvariant());
        return Math.Max(Of(p, q), Of(Sound(p), Sound(q)));
    }

    private static string Sound(string word)
    {
        var s = word.Replace("ph", "f", StringComparison.Ordinal).Replace("ck", "k", StringComparison.Ordinal).Replace('c', 'k').Replace('q', 'k').Replace('z', 's').Replace('y', 'i');
        return Repeated().Replace(s, "$1");
    }

    [GeneratedRegex(@"(.)\1+")]
    private static partial Regex Repeated();

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
            d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++)
            d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }

    private static string Key(string text) => string.Concat(Tokens(text).Select(t => Stem(t))).ToLowerInvariant();

    private static string Digits(string text) => string.Concat(text.Where(char.IsAsciiDigit));

    private static string WithoutBrackets(string name) => Brackets().Replace(name, " ") is { } plain && plain.Trim().Length > 0 ? plain : name;

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Brackets();

    private static List<string> Tokens(string text) => Word().Matches(text.Replace(".", "", StringComparison.Ordinal)).Select(m => m.Value).ToList();

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex Word();
}
