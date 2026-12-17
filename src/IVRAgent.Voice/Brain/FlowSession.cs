using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// Which identity values are a flow's own, and which of those its model may read
internal static class FlowIdentity
{
    // The names this flow's definition (and the application's message save) speaks of: a value known by the number that it never names is not its business
    public static HashSet<string> NamesUsedBy(Flow flow, IEnumerable<string>? alsoUsed = null) =>
        System.Text.RegularExpressions.Regex.Matches(System.Text.Json.JsonSerializer.Serialize(flow) + " " + string.Join(" ", alsoUsed ?? []), "[A-Za-z_][A-Za-z0-9_]*")
            .Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public const string Present = "yes";

    public static IReadOnlyDictionary<string, string> ForModel(Flow flow, IReadOnlyDictionary<string, string>? values) =>
        (values ?? new Dictionary<string, string>()).ToDictionary(v => v.Key, v => flow.AiSees.Contains(v.Key, StringComparer.OrdinalIgnoreCase) ? v.Value : Present, StringComparer.OrdinalIgnoreCase);
}

// What ONE flow has in ONE call: its conversation, what its lookups found and verified, the details it collects, its tools and its guard. Nothing in here is
// seen by another flow. A flow the call comes back to finds its own again. What belongs to the CALL (who the number says is calling, wrong passcode tries,
// the words for the speech recogniser) is in CallIdentity.
internal sealed class FlowSession
{
    public FlowSession(CallIdentity identity)
    {
        Lookups = new LookupState(identity);
    }

    public List<ChatMessage> History { get; } = [];
    public LookupState Lookups { get; }
    public Flow Flow { get; set; } = null!;
    public CallMemory Memory { get; set; } = null!;
    public BrainTools Tools { get; set; } = null!;
    public ClaimGuard Guard { get; set; } = null!;

    // What the caller said in their last turn, and in their last two: what a value given to a tool must come from
    public string LatestCallerWords() => History.LastOrDefault(m => m.Role == "user")?.Content ?? "";

    public string CallerWords() => string.Join(" ", History.Where(m => m.Role == "user").TakeLast(2).Select(m => m.Content));
}
