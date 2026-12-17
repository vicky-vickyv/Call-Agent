using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// "More" after an answer in a structured flow: the model is reminded of its own last answer, so it gives the next step instead of saying it again
// (the data flows page their lists in AgentOrchestrator.Offers.cs).
public sealed partial class ConversationBrain
{
    // Seen live 2026-11-18: after "There are 706 tests ... want the levels?", "more" got the same sentence again in about one call in four. Null when the caller did not ask for more.
    private ChatMessage? MoreNote()
    {
        lock (_gate)
        {
            if (LatestSpokenWords() is not { } said)
                return null;
            var lastAgent = _history.Take(_history.Count - 1).LastOrDefault(m => m.Role == "assistant" && !string.IsNullOrWhiteSpace(m.Content))?.Content;
            if (string.IsNullOrWhiteSpace(lastAgent) || !ListFollowUps.IsMoreRequest(said, lastAgent))
                return null;
            return ChatMessage.System(Policy.Policy.Current.Text("moreAsked", ("last", lastAgent.Trim()), ("offer", ListFollowUps.LastSentence(lastAgent).Trim())));
        }
    }

    // The caller's latest words, when the latest message is theirs and spoken (not keys typed on the keypad). Under the lock.
    private string? LatestSpokenWords() =>
        _history.Count > 0 && _history[^1] is { Role: "user" } latest && !KeypadText.IsTyped(latest.Content) ? latest.Content : null;
}
