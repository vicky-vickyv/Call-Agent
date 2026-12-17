using System.Text.RegularExpressions;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Session;

public sealed record BargeInVerdict(bool Cut, string Why);

// The rules of a barge-in, apart from the call so they can be tested on their own (the same rules as the browser agent's barge-in, for a phone line).
// The call asks while the agent's audio is playing, for each new set of words Flux reports (its Update, about every 0.25 s, and the end of the turn).
public static partial class BargeIn
{
    public static BargeInVerdict Judge(BargeInOptions options, string? words, double? confidence, long speakingForMs, string? agentText)
    {
        if (!options.Enabled)
            return No("barge-in is off (Agent:BargeIn:Enabled)");
        var fillers = Set(options.FillerWords);
        var said = Words(words).Where(w => !fillers.Contains(w)).ToList();
        if (said.Count == 0)
            return No("no words yet");
        var listening = Set(options.Backchannels);
        if (listening.Count > 0 && said.All(listening.Contains))
            return No("the caller is only showing they are listening");
        if (speakingForMs < options.ArmDelayMs)
            return No($"the agent's audio had been going out for only {speakingForMs} ms (Agent:BargeIn:ArmDelayMs {options.ArmDelayMs})");
        if (confidence is { } c && c < options.MinConfidence)
            return No($"Flux is only {c:0.00} sure of the words (Agent:BargeIn:MinConfidence {options.MinConfidence:0.00})");
        if (said.Count >= Math.Max(1, options.EchoMinWords) && IsRunOf(said, Words(agentText)))
            return No("the words are part of what the agent is saying: its own voice coming back");

        var interrupting = Set(options.InterruptWords);
        if (said.Count < Math.Max(1, options.MinWords) && !said.All(interrupting.Contains))
            return No($"{said.Count} word(s) that do not ask the agent to stop (Agent:BargeIn:MinWords {options.MinWords})");
        return new BargeInVerdict(true, $"{said.Count} word(s) after {speakingForMs} ms of the agent's audio{(confidence is { } sure ? $", confidence {sure:0.00}" : "")}");
    }

    private static BargeInVerdict No(string why) => new(false, why);

    // Words said over the agent that are worth keeping for the next turn (KeepWordsSaidOver): not only fillers or "yeah", and not a run of the agent's own words (its echo)
    public static bool WorthKeeping(BargeInOptions options, string? words, string? agentText)
    {
        var fillers = Set(options.FillerWords);
        var said = Words(words).Where(w => !fillers.Contains(w)).ToList();
        if (said.Count == 0)
            return false;
        var listening = Set(options.Backchannels);
        return !(listening.Count > 0 && said.All(listening.Contains)) && !IsRunOf(said, Words(agentText));
    }

    // The words of a settings list, each split as Words does ("uh huh" is "uh" and "huh")
    private static HashSet<string> Set(IEnumerable<string> list) => list.SelectMany(Words).ToHashSet(StringComparer.Ordinal);

    // What of text the caller can have heard after heardMs of its audio, at charsPerSecond: cut at the last whole word, with "..." to show it
    // was cut off. All of it when the time covers it (or no speed is set); empty when nothing was heard.
    public static string Heard(string? text, long heardMs, double charsPerSecond)
    {
        var whole = (text ?? "").Trim();
        if (charsPerSecond <= 0 || whole.Length == 0)
            return whole;
        var chars = (int)(Math.Max(0, heardMs) / 1000.0 * charsPerSecond);
        if (chars >= whole.Length)
            return whole;
        if (chars <= 0)
            return "";
        var cut = whole.LastIndexOf(' ', chars);
        var part = (cut > 0 ? whole[..cut] : whole[..chars]).TrimEnd(' ', ',', ';', ':', '-');
        return part.Length == 0 ? "" : part + "...";
    }

    // The words of a text, lower case, without punctuation ("I'm" stays one word)
    public static List<string> Words(string? text) =>
        WordPattern().Matches((text ?? "").ToLowerInvariant().Replace("'", "")).Select(m => m.Value).ToList();

    // said is a run of words of spoken, in the same order with nothing between
    private static bool IsRunOf(List<string> said, List<string> spoken)
    {
        for (var start = 0; start + said.Count <= spoken.Count; start++)
        {
            var i = 0;
            while (i < said.Count && spoken[start + i] == said[i])
                i++;
            if (i == said.Count)
                return true;
        }
        return false;
    }

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex WordPattern();
}
