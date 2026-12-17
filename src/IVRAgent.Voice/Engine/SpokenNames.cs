using System.Globalization;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Engine;

// How names from the database are said aloud. Only the saying changes: lookups and matching still use what is stored.
public static class SpokenNames
{
    // A project's everyday name: the one in brackets ("Keel Grant Node (Bitfarms)" is "Bitfarms"), else without a first word that another
    // project starts with too ("Hut8 Riverbend" is "Riverbend"). If two would end up the same, both keep their full names.
    public static IReadOnlyDictionary<string, string> Projects(IReadOnlyList<string> full)
    {
        var shared = full.Select(n => n.Split(' ')[0]).GroupBy(w => w, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string Short(string name)
        {
            if (Regex.Match(name, @"\(([^()]{3,})\)\s*$") is { Success: true } brackets)
                return brackets.Groups[1].Value.Trim();
            var space = name.IndexOf(' ');
            return space > 0 && shared.Contains(name[..space]) && name.Length - space > 3 ? name[(space + 1)..].Trim() : name;
        }
        var shorts = full.Distinct().ToDictionary(n => n, Short);
        var twice = shorts.Values.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return shorts.ToDictionary(p => p.Key, p => twice.Contains(p.Value) ? p.Key : p.Value);
    }

    // A long tag is a place code followed by what the thing is called: "BP-B1-60.25-MHC-FWU11" is said "FWU11". A shorter or spaced one is said whole.
    public static string Tag(string tag)
    {
        var parts = tag.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (tag.Length <= 14 || tag.Contains(' ') || parts.Length < 3)
            return tag;
        var from = parts.Length - 1;
        // a bare number needs the part before it ("IT-01"); a pair of the same thing is kept whole ("BATS01-BATS02")
        while (from > 0 && (!parts[from].Any(char.IsLetter) || Letters(parts[from - 1]) == Letters(parts[from]) && parts[from - 1].Any(char.IsDigit)))
            from--;
        return string.Join("-", parts[from..]);
    }

    // the place part of a long tag ("60.25"), to tell apart two things whose short tags are the same; empty if it has none
    public static string Place(string tag) => Regex.Match(tag, @"(?<=-)\d+[A-Z]?\.\d+(?=-)").Value;

    private static string Letters(string part) => new(part.Where(char.IsLetter).ToArray());

    private static readonly HashSet<string> ShortWords = new(StringComparer.OrdinalIgnoreCase) { "AND", "THE", "FOR", "OF", "ICE", "ALL", "AIR", "NEW", "OLD", "ONE", "TWO", "BOX", "FAN", "GAS", "OIL" };

    // "YORK FACTORY DIRECT" is said "York Factory Direct". Only a name written all in capitals is touched; short ones and codes ("RTU", "RL") stay.
    public static string NormalCase(string name)
    {
        if (name.Any(char.IsLower))
            return name;
        return Regex.Replace(name, @"\b[A-Z']+\b", m =>
            ShortWords.Contains(m.Value) || m.Value.Length >= 4 && m.Value.IndexOfAny(['A', 'E', 'I', 'O', 'U', 'Y']) >= 0
                ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(m.Value.ToLowerInvariant()) : m.Value);
    }
}
