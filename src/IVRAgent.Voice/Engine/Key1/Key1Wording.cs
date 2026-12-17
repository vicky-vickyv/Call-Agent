using System.Text;
using System.Text.RegularExpressions;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine.Key1;

// The model's words. SayAsync is the second call of a data question: it words the reply from facts the code has already read. A reply that holds a number
// that is not in those facts, or drops a tag that was to be read out, is thrown away and the plain template is said.
public static class Key1Wording
{
    private const string Prompt =
        """
        You are on a phone call, answering a caller about their construction projects. Reply to what they asked, in one or two short spoken sentences.
        Use only the facts given, and go straight to the answer. Name a project once: the short name the caller used and the full name are the same project. Begin with "yes" or "no" only if they asked a yes-or-no question,
        such as "are any signed?". A question starting how many, what, which or when never begins with yes or no.
        THE ANSWER is what the database says to this question: your reply must agree with it. Say which project it is about, or that it is all of them.
        Write numbers as digits, and copy names and tags exactly. If the answer reads out a list, keep every item, with how many there are of each,
        and if it says these are the first or the next few, say so.
        Talk the way a person would: "none have started yet", not "0 started"; leave out the database's way of putting things.
        If the facts do not answer the question, say you don't have that. Never say which project is ahead or behind, and never give percentages.
        Ask no question of your own at the end: the next question is added for you.
        """;

    // speak: when given, each sentence is spoken as soon as it is written and has passed the checks, and what is returned has all been spoken.
    // A list, or an answer with tags to keep, is not spoken this way: what is missing from it shows only at the end.
    public static async Task<string> SayAsync(IChatStreamer model, string question, string answer, string otherFacts,
        IEnumerable<string> mustKeep, IEnumerable<string> projects, string tag, CancellationToken ct, Func<string, Task>? speak = null)
    {
        ChatMessage[] messages = [ChatMessage.System(Prompt), ChatMessage.User($"Caller asked: {question}\nTHE ANSWER: {answer}\nOther facts:\n{otherFacts}")];
        var facts = $"{question} {answer} {otherFacts}";
        var keep = mustKeep.ToList();
        if (speak is not null && keep.Count == 0 && !answer.Contains("; "))
            return await Stream(model, messages, answer, facts, projects.ToList(), tag, speak, ct);
        var said = await Ask(model, messages, tag, ct);
        return said.Length > 0 && Faithful(said, facts, keep) && !NamesTwice(said, answer, projects) ? said : answer;
    }

    // a sentence that has another one starting after it
    private static readonly Regex Sentence = new(@"^\s*(.+?[.!?])\s+(?=[A-Z0-9])", RegexOptions.Singleline);

    private static async Task<string> Stream(IChatStreamer model, ChatMessage[] messages, string answer, string facts, List<string> projects,
        string tag, Func<string, Task> speak, CancellationToken ct)
    {
        var spoken = new List<string>();
        var waiting = new StringBuilder();
        var refused = false;

        // the same checks as for a whole reply, made on each sentence before it is heard
        async Task Check(string sentence)
        {
            sentence = Capital(sentence.Trim());
            if (sentence.Length == 0)
                return;
            if (!Faithful(sentence, facts, []) || NamesTwice(string.Join(" ", spoken.Append(sentence)), answer, projects))
            {
                refused = true;
                return;
            }
            spoken.Add(sentence);
            await speak(sentence);
        }

        try
        {
            await foreach (var delta in model.StreamAsync(messages, null, tag, ct))
            {
                if (delta is not TextDelta piece)
                    continue;
                waiting.Append(piece.Text);
                while (!refused && Sentence.Match(waiting.ToString()) is { Success: true } whole)
                {
                    waiting.Remove(0, whole.Length);
                    await Check(whole.Groups[1].Value);
                }
                if (refused)
                    break;
            }
            if (!refused)
                await Check(waiting.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            refused = true;
        }
        // nothing usable: the plain answer is said. Gone wrong part way: only what of it has not been heard, so nothing is said twice
        var rest = spoken.Count == 0 ? answer : refused ? Unheard(answer, string.Join(" ", spoken)) : "";
        if (rest.Length > 0)
        {
            spoken.Add(rest);
            await speak(rest);
        }
        return string.Join(" ", spoken);
    }

    // the sentences of the answer that hold a figure not heard yet; an answer with no figures is said whole
    private static string Unheard(string answer, string heard)
    {
        if (Numbers(answer).Count == 0)
            return answer;
        var known = Numbers(heard);
        return string.Join(" ", Regex.Split(answer, @"(?<=[.!?])\s+(?=[A-Z0-9])").Where(s => !Numbers(s).IsSubsetOf(known)));
    }

    // "Bitfarms has 12 assets on Keel (Bitfarms)": a word of a project's name said more than once, and more often than the answer says it
    public static bool NamesTwice(string said, string answer, IEnumerable<string> projects) =>
        projects.SelectMany(p => Regex.Matches(p, @"\w{4,}").Select(m => m.Value)).Any(word => Times(said, word) > Math.Max(1, Times(answer, word)));

    private static int Times(string text, string word) => Regex.Matches(text, $@"\b{word}\b", RegexOptions.IgnoreCase).Count;

    private const string TalkPrompt =
        """
        You are a friendly assistant on a phone call about the caller's construction projects. Reply to what they just said, in one or two short spoken sentences.
        Sound like a person: first respond to their actual words (greet them back if they greet you, answer "how are you"), then, briefly, what they can do next.
        Read what you have already said, and never say the same sentence twice: put it a new way, shorter each time.
        State no facts, names or numbers beyond what is written below, and promise nothing it does not allow.
        """;

    // talk that needs no data: greetings, "I don't have it", small talk. The model is told nothing it could leak.
    public static async Task<string> TalkAsync(IChatStreamer model, string situation, IEnumerable<ChatMessage> before, string words,
        string fallback, string tag, CancellationToken ct)
    {
        var said = await Ask(model, [ChatMessage.System($"{TalkPrompt}\n{situation}"), .. before.TakeLast(6), ChatMessage.User(words)], tag, ct);
        return said.Length > 0 && Numbers(said).IsSubsetOf(Numbers(situation)) ? said : fallback;
    }

    private static async Task<string> Ask(IChatStreamer model, ChatMessage[] messages, string tag, CancellationToken ct)
    {
        var text = new StringBuilder();
        try
        {
            await foreach (var delta in model.StreamAsync(messages, null, tag, ct))
                if (delta is TextDelta piece)
                    text.Append(piece.Text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "";
        }
        return Capital(text.ToString().Trim());
    }

    private static string Capital(string said) => said.Length == 0 ? said : char.ToUpperInvariant(said[0]) + said[1..];   // the model sometimes starts "yes, ..."

    public static bool Faithful(string said, string facts, IEnumerable<string> mustKeep) =>
        Numbers(said).IsSubsetOf(Numbers(facts)) && mustKeep.All(k => said.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> Numbers(string text) =>
        Regex.Matches(Regex.Replace(text, @"(?<=\d),(?=\d{3})", ""), @"\d+").Select(m => m.Value.TrimStart('0')).ToHashSet();
}
