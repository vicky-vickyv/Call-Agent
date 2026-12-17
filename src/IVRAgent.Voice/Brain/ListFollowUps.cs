using System.Text.RegularExpressions;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Voice.Brain;

// The caller's answer to a list the agent has just given, worked out by the application so the next lookup does not depend on the model choosing it
// (ConversationBrain.ListFollowUps.cs runs it). Two cases, both set up in the flow, so no column or argument name of any business is in this code:
//   a PICK   a list lookup with "groups" gave groups instead of names ("722 with no level yet: 462 ..., 156 ... which one?") and the caller names one ("the second
//            kind"): its values are added to the lookup's arguments. Seen live 2026-11-18: the model answered such picks from the group rows ("20", for 9).
//   MORE     the agent said part of a ranked list (a query a "pages" lookup continues) and the caller asks for more ("keep going"): the next batch starts after the
//            highest rank said. Seen live: "more detail" got the same three again in about half the calls.
// A name or value is recognised by its distinctive words: those not shared by every value it could be ("harlow" in "Harlow Cedar Point" and "Harlow Cedar Ridge").
public static partial class ListFollowUps
{
    // ── a pick ──────────────────────────────────────────────────────────────────────────────────────

    public sealed record Pick(string Argument, string Value);

    // The rows are groups to choose from: there are two or more, and every one is marked as a group
    public static bool AreGroups(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, FlowGroups groups) =>
        rows.Count > 1 && rows.All(r => string.Equals(Get(r, groups.Column)?.Trim(), groups.Value, StringComparison.OrdinalIgnoreCase));

    // The group the caller's words pick: a value of a column that is also an argument of the lookup (and differs between the groups), whose distinctive words the caller
    // said, at least half of them, with no other value as likely. Null when nothing is that clear: the model asks.
    public static Pick? PickGroup(string said, IReadOnlyList<IReadOnlyDictionary<string, string?>> groups, IEnumerable<string> arguments, FlowGroups marker)
    {
        if (string.IsNullOrWhiteSpace(said) || groups.Count < 2)
            return null;
        var heard = Words(said).Where(w => !Filler.Contains(w)).ToHashSet();
        if (heard.Count == 0)
            return null;

        var scored = new List<(string Argument, string Value, double Score)>();
        foreach (var argument in arguments)
        {
            var column = groups[0].Keys.FirstOrDefault(k => k.Equals(argument, StringComparison.OrdinalIgnoreCase) && !k.Equals(marker.Column, StringComparison.OrdinalIgnoreCase));
            if (column is null)
                continue;
            var values = Values(groups, column);
            if (values.Count < 2)
                continue;   // one value: the groups do not differ in it
            foreach (var (value, own) in Distinctive(values))
                if (own.Count(heard.Contains) is > 0 and var found)
                    scored.Add((column, value, (double)found / own.Count));
        }
        if (scored.Count == 0)
            return null;
        var best = scored.Max(s => s.Score);
        var top = scored.Where(s => s.Score == best).ToList();
        return best >= 0.5 && top.Count == 1 ? new Pick(top[0].Argument, top[0].Value) : null;
    }

    // ── more ────────────────────────────────────────────────────────────────────────────────────────

    // Scope: the scope the agent's words were about (null: all of them together); FromRank: the first rank of the next batch; Found: how many of the list they named
    public sealed record Batch(string? Scope, int FromRank, int Found);

    // The caller asks for more of what was just said ("more", "more detail", "keep going", "the next ones"), or says a plain yes to the agent's last question offering
    // more; not when they name another thing the flow looks up (otherTopics, from TopicWords: "more about the <other thing>")
    public static bool IsMoreRequest(string said, string lastAgent, IReadOnlySet<string>? otherTopics = null)
    {
        var text = Spaces().Replace(NotWord().Replace(said.ToLowerInvariant(), " "), " ").Trim();
        if (text.Length == 0 || text.Split(' ').Length > 6)
            return false;
        if (otherTopics is { Count: > 0 } && text.Split(' ').Select(Stem).Any(otherTopics.Contains))
            return false;
        if (More().IsMatch(text))
            return true;
        var question = LastSentence(lastAgent).ToLowerInvariant();
        return Yes().IsMatch(text) && OfferedMore().IsMatch(question)
            && !(otherTopics is { Count: > 0 } && Words(question).Any(otherTopics.Contains));   // "would you like the next level?" offers another thing
    }

    // The words of the flow's other lookups' names (the things a caller can ask about besides the paged list), without the list's own words and generic ones
    public static IReadOnlySet<string> TopicWords(IEnumerable<string> otherQueryNames, IEnumerable<string> listQueryNames)
    {
        static IEnumerable<string> Parts(string name) => name.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries).Select(Stem);
        var own = listQueryNames.SelectMany(Parts).ToHashSet();
        return otherQueryNames.SelectMany(Parts).Where(w => w.Length >= 4 && !own.Contains(w) && !Generic.Contains(w)).ToHashSet();
    }

    // The next batch of the ranked list the agent's last words were saying: null when they named fewer than two of its rows (they were not saying it) or the whole
    // list has been said
    public static Batch? NextBatch(string lastAgent, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, FlowPages pages)
    {
        if (string.IsNullOrWhiteSpace(lastAgent) || rows.Count == 0)
            return null;
        var said = lastAgent.ToLowerInvariant();

        // the scope the words name (a project of the list), else all of them together
        string? scope = null;
        if (pages.Scope is { } scopeColumn)
        {
            var scopes = Values(rows, scopeColumn).Where(v => !v.Equals(pages.AllScope, StringComparison.OrdinalIgnoreCase)).ToList();
            var heard = Words(said).ToHashSet();
            var named = Distinctive(scopes).Where(s => s.Own.Count > 0 && s.Own.All(heard.Contains)).Select(s => s.Value).ToList();
            scope = named.Count == 1 ? named[0] : null;
        }
        bool InScope(IReadOnlyDictionary<string, string?> row) => pages.Scope is not { } column
            || string.Equals(Get(row, column)?.Trim(), scope ?? pages.AllScope, StringComparison.OrdinalIgnoreCase);

        var ranked = rows.Where(InScope).Select(r => (Name: Get(r, pages.Name)?.Trim(), Rank: int.TryParse(Get(r, pages.Rank), out var rank) ? rank : 0))
            .Where(r => r.Rank > 0 && !string.IsNullOrEmpty(r.Name)).DistinctBy(r => r.Rank).ToList();
        var found = ranked.Where(r => said.Contains(r.Name!.ToLowerInvariant())).ToList();
        if (found.Count < 2)
            return null;
        var last = found.Max(r => r.Rank);
        var count = pages.Count is { } countColumn ? rows.Where(InScope).Select(r => int.TryParse(Get(r, countColumn), out var n) ? n : 0).DefaultIfEmpty(0).Max() : 0;
        return count > 0 && last >= count ? null : new Batch(scope, last + 1, found.Count);
    }

    // ── shared ──────────────────────────────────────────────────────────────────────────────────────

    private static string? Get(IReadOnlyDictionary<string, string?> row, string column) => row.TryGetValue(column, out var value) ? value : null;

    private static List<string> Values(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, string column) =>
        rows.Select(r => Get(r, column)).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // Each value with its distinctive words: its words that not every value shares
    private static IEnumerable<(string Value, List<string> Own)> Distinctive(List<string> values)
    {
        var words = values.ToDictionary(v => v, v => Words(v).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        var shared = values.Count < 2 ? [] : words.Values.Skip(1).Aggregate(new HashSet<string>(words.Values.First()), (all, w) => { all.IntersectWith(w); return all; });
        return values.Select(v => (v, words[v].Where(w => !shared.Contains(w)).ToList()));
    }

    // Lower-case words, a plural's s dropped, small numbers said as words written as digits ("two" is "2"; "one" only after "level", since "the first one" picks nothing)
    private static IEnumerable<string> Words(string text)
    {
        foreach (Match m in Word().Matches(LevelOne().Replace(text.ToLowerInvariant(), "level 1")))
            yield return Numbers.TryGetValue(m.Value, out var digit) ? digit : Stem(m.Value);
    }

    private static string Stem(string word) => word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss") ? word[..^1] : word;

    // The last sentence of a text: the question the agent ended with
    public static string LastSentence(string text)
    {
        var trimmed = text.TrimEnd();
        var cut = trimmed.TrimEnd('?', '!', '.').LastIndexOfAny(['.', '!', '?']);
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    private static readonly Dictionary<string, string> Numbers = new()
    {
        ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["ten"] = "10",
    };

    // Words that never pick a group on their own
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "one", "ones", "those", "these", "that", "this", "them", "please", "ok", "okay", "yes", "yeah", "just", "and", "or", "of", "in", "at", "on",
        "for", "to", "i", "me", "my", "we", "want", "would", "like", "let", "s", "go", "with", "what", "about", "show", "tell", "give", "read", "list",
    };

    // Words of lookup names that say nothing about the thing asked about
    private static readonly HashSet<string> Generic = ["list", "find", "count", "summary", "recent", "recognise", "verify", "user", "caller", "status", "detail"];

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NotWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"\blevel\s+one\b")]
    private static partial Regex LevelOne();

    [GeneratedRegex(@"\b(?:more|keep going|go on|carry on|continue|next|the rest|in detail|tell me more|what else is there)\b")]
    private static partial Regex More();

    [GeneratedRegex(@"^(?:yes|yeah|yep|sure|ok|okay|please|go ahead)(?: please| go ahead)?$")]
    private static partial Regex Yes();

    [GeneratedRegex(@"\b(?:next|more|other|remaining|rest)\b")]
    private static partial Regex OfferedMore();
}
