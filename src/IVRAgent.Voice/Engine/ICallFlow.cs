using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine;

// the request a flow will make to the model for words it has not been given yet
public sealed record EngineRequest(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ToolDefinition> Tools, string ForceTool);

// What a phone call needs from a desk of the new engine
public interface ICallFlow
{
    // speaks a short line while something is still being looked up
    Func<string, Task>? SayNow { get; set; }
    // when set, the whole reply is spoken through this, and what HandleAsync returns has then already been spoken
    Func<string, Task>? SayPart { get; set; }
    // how many things have been saved that cannot be undone (a message, a booking)
    int Saved { get; }
    bool Ended { get; }
    Task<string> HandleAsync(string words, CancellationToken ct = default);

    // the caller spoke over the last reply, so not all of it was heard. heard: about how much of it was, when that is known
    void CutOff(string? heard = null) { }
    // names in the caller's own data that the speech recognition should listen for
    IEnumerable<string> Keyterms => [];
    // what would be asked of the model if the caller's turn ended with these words, so it can be started early. Null: nothing would be asked
    EngineRequest? Preview(string words) => null;
}

// What a desk says to something it cannot help with
public static class OffTopic
{
    // a price, a bill, a refund: the desk has none of it, but the team does
    public const string NoPrices = "I don't have any prices or billing details. Would you like to leave a message for the team?";

    public const string Offer = "Sorry, I can't help with that here. Would you like to leave a message for the team?";

    // a greeting, thanks, a yes, a question about what the agent can do, or a word or two: answered, but no message is offered
    public static bool IsAsking(string words) =>
        words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 2
        && !System.Text.RegularExpressions.Regex.IsMatch(words,
            @"^\W*(hi|hello|hey|good (morning|afternoon|evening|day)|thanks|thank you|ok|okay|alright|great|nice|cool|hmm+|um+|sorry|yes|yeah|yep|yup|sure|please|go ahead|tell me)\b|\bhow are you\b|\bwhat (can|do) you\b|\bcan you (help|hear)\b|\bwho (are|is) (you|this)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}

// When the database or the model fails twice running, the caller is not just apologised to again: a message for the team is offered.
// The answer is read here without the model, which may be what is down.
public static class KeepsFailing
{
    public const string Offer = "Sorry, I'm still having trouble. Would you like to leave a message for the team instead?";
    public const string Yes = @"^\W*(yes|yeah|yep|sure|ok|okay|please)\b";
    public const string No = @"^\W*(no|nope|not now)\b";
}
