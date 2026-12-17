using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Brain;

// Whether the caller asks for more of what the agent just said ("more", "keep going", or a plain yes to an offer of more), and the agent's last sentence.
public static partial class ListFollowUps
{
    public static bool IsMoreRequest(string said, string lastAgent)
    {
        var text = Spaces().Replace(NotWord().Replace(said.ToLowerInvariant(), " "), " ").Trim();
        if (text.Length == 0 || text.Split(' ').Length > 6)
            return false;
        if (More().IsMatch(text))
            return true;
        return Yes().IsMatch(text) && OfferedMore().IsMatch(LastSentence(lastAgent).ToLowerInvariant());
    }

    // The last sentence of a text: the question the agent ended with
    public static string LastSentence(string text)
    {
        var trimmed = text.TrimEnd();
        var cut = trimmed.TrimEnd('?', '!', '.').LastIndexOfAny(['.', '!', '?']);
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NotWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\b(?:more|keep going|go on|carry on|continue|next|the rest|in detail|tell me more|what else is there)\b")]
    private static partial Regex More();

    [GeneratedRegex(@"^(?:yes|yeah|yep|sure|ok|okay|please|go ahead)(?: please| go ahead)?$")]
    private static partial Regex Yes();

    [GeneratedRegex(@"\b(?:next|more|other|remaining|rest)\b")]
    private static partial Regex OfferedMore();
}
