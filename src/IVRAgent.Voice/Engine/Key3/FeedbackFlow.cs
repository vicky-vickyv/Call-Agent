using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine.Key3;

// Key 3, after the team member has talked to the caller and the call comes back: did they get what they wanted?
// Yes: goodbye. No: what was missing is passed to the team. Nothing else is asked, said or promised.
public sealed class FeedbackFlow(IChatStreamer model, ISubmissionStore store, string callSid, string tag) : ICallFlow
{
    public const string Question = "Did that call give you what you were looking for?";
    private const string WhatWasMissing = "I'm sorry to hear that. What was missing?";
    private const string Glad = "Glad to hear it. Goodbye.";

    private bool _asked;        // "what was missing?" is waiting for its answer
    private bool _unsureOnce;
    private string _last = Question;

    public bool Ended { get; private set; }
    public int Saved { get; private set; }
    public Func<string, Task>? SayNow { get; set; }
    public Func<string, Task>? SayPart { get; set; }
    public Action<string>? Trail { get; set; }
    public EngineRequest? Preview(string words) => Ended || _asked || words.Length == 0 ? null : Request(words);

    public async Task<string> HandleAsync(string words, CancellationToken ct = default)
    {
        words = words.Trim();
        var said = await Reply(words, ct);
        Trail?.Invoke(JsonSerializer.Serialize(new { at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), call = tag, desk = "feedback", heard = words, said }));
        _last = said;
        if (SayPart is not null)
            await SayPart(said);
        return said;
    }

    private async Task<string> Reply(string words, CancellationToken ct)
    {
        bool Is(string pattern) => Regex.IsMatch(words, pattern, RegexOptions.IgnoreCase);

        if (Ended)
            return "Goodbye.";
        if (Is(@"\b(repeat|say that again|come again|pardon)\b"))
            return _last;
        if (_asked)
            return Is(@"^(no|nothing|never ?mind|forget it|it's fine|that's all)( thanks| thank you)?\W*$")
                ? End("No problem. Thank you, and goodbye.")
                : PassOn(words);
        // the plain answers need no model
        if (Is(@"^(yes|yeah|yep|it did|they did|yes it did|yes they did|all good|perfect)( thanks| thank you)?\W*$"))
            return End(Glad);
        if (Is(@"^(no|nope|not really|no it didn't|no they didn't|it didn't|they didn't)\W*$"))
            return Ask();

        string answer, missing;
        try
        {
            (answer, missing) = await Understand(words, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return "Sorry, I didn't catch that. Did you get what you needed?";
        }
        switch (answer)
        {
            case "happy":
                return End(Glad);
            case "unhappy":
                return missing.Length > 0 ? PassOn(missing) : Ask();
            default:
                if (_unsureOnce)
                    return End("Thanks for letting me know. Goodbye.");
                _unsureOnce = true;
                return "Sorry, did you get what you needed?";
        }
    }

    private string Ask()
    {
        _asked = true;
        return WhatWasMissing;
    }

    private string PassOn(string message)
    {
        try
        {
            store.Save("message", "satisfaction_check", callSid, new Dictionary<string, string>(), message);
        }
        catch (Exception)
        {
            return End("Sorry, I couldn't save that. Thank you, and goodbye.");
        }
        Saved++;
        return End("I've passed your message to the team. Thank you, and goodbye.");
    }

    private string End(string line)
    {
        Ended = true;
        return line;
    }

    private const string Prompt =
        """
        A caller on a phone line has just spoken to someone from our team and was asked whether that call gave them what they were looking for.
        Report their reply by calling the function. answer: happy (they got what they wanted, or are satisfied), unhappy (they did not, or something
        is still missing), unsure (anything else, or you cannot tell). missing: only if they say what they did not get or still need, in their own
        words; otherwise empty.
        """;

    private static readonly ToolDefinition Tool = new("feedback", "How the call went.",
        """
        {"type":"object","additionalProperties":false,"required":["answer","missing"],
         "properties":{"answer":{"type":"string","enum":["happy","unhappy","unsure"]},"missing":{"type":"string"}}}
        """, Strict: true);

    private EngineRequest Request(string words) => new([ChatMessage.System(Prompt), ChatMessage.Assistant(_last), ChatMessage.User(words)], [Tool], Tool.Name);

    private async Task<(string Answer, string Missing)> Understand(string words, CancellationToken ct)
    {
        var request = Request(words);
        await foreach (var delta in model.StreamAsync(request.Messages, request.Tools, tag, ct, request.ForceTool))
            if (delta is ToolCallsDelta { Calls.Count: > 0 } made)
            {
                var a = JsonDocument.Parse(made.Calls[0].ArgumentsJson).RootElement;
                return (a.GetProperty("answer").GetString() ?? "unsure", a.GetProperty("missing").GetString()?.Trim() ?? "");
            }
        return ("unsure", "");
    }
}
