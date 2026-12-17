using System.Text.Json.Nodes;

namespace IVRAgent.Voice.Calls;

// Exact numbers about how the conversation went, counted from the call's own record: nothing here is asked of a model. Saved in the review next to the measures of the audio.
public sealed record ConversationStats(
    int CallerTurns, int AssistantReplies, int CallerWords, int AssistantWords, int LongestReplyWords, int KeysPressed, int Lookups, int HandOffs, int GuardReplaced,
    int CutOffReplies, int Interruptions, int FailedReplies, int LowConfidenceTurns, double? AverageConfidence, double? LowestConfidence, int? AverageFirstAudioMs, int? SlowestFirstAudioMs)
{
    // A caller turn recognised with less confidence than this counts as shaky
    public const double ShakyConfidence = 0.8;

    // A caller line that is a key press (a menu key, digits typed on the keypad), not something the caller said
    public static bool IsKeyLine(TranscriptLine t) => t.Who == "caller" && t.Note is { } n && (n.StartsWith("menu:", StringComparison.Ordinal) || n.Contains("typed on the keypad", StringComparison.Ordinal));

    // The words the caller SAID to the assistant (key presses are not words): 0 for a caller who only pressed keys or said nothing
    public static int SpokenWords(CallRecord r) => r.Transcript
        .Where(t => t.Who == "caller" && !IsKeyLine(t) && !string.IsNullOrWhiteSpace(t.Text))
        .Sum(t => t.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);

    public static ConversationStats From(CallRecord r)
    {
        static int Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var caller = r.Transcript.Where(t => t.Who == "caller" && !string.IsNullOrWhiteSpace(t.Text)).ToList();
        var agent = r.Transcript.Where(t => t.Who == "agent" && !string.IsNullOrWhiteSpace(t.Text)).ToList();
        var confidences = r.TurnLog.Select(t => t.SttConfidence).OfType<double>().ToList();
        var firstAudio = r.TurnLog.Select(t => t.FirstAudioMs).OfType<long>().ToList();

        return new ConversationStats(
            CallerTurns: r.Counters?.Turns ?? caller.Count,
            AssistantReplies: r.Counters?.Replies ?? r.TurnLog.Count,
            CallerWords: caller.Sum(t => Words(t.Text)),
            AssistantWords: agent.Sum(t => Words(t.Text)),
            LongestReplyWords: agent.Select(t => Words(t.Text)).DefaultIfEmpty(0).Max(),
            KeysPressed: r.Counters?.KeysPressed ?? 0,
            Lookups: r.Tools.Count(t => t.Name == "lookup"),
            HandOffs: r.Tools.Count(t => t.Name == "hand_off"),
            GuardReplaced: r.Guarded.Count,
            CutOffReplies: r.Transcript.Count(t => t.Note?.StartsWith("cut off", StringComparison.Ordinal) == true),
            Interruptions: r.TurnLog.Count(t => t.Interrupted),
            FailedReplies: r.Counters?.Failures ?? r.TurnLog.Count(t => t.Outcome == "failed"),
            LowConfidenceTurns: confidences.Count(c => c < ShakyConfidence),
            AverageConfidence: confidences.Count == 0 ? null : Math.Round(confidences.Average(), 3),
            LowestConfidence: confidences.Count == 0 ? null : Math.Round(confidences.Min(), 3),
            AverageFirstAudioMs: firstAudio.Count == 0 ? null : (int)Math.Round(firstAudio.Average()),
            SlowestFirstAudioMs: firstAudio.Count == 0 ? null : (int)firstAudio.Max());
    }

    public JsonObject ToJson() => new()
    {
        ["callerTurns"] = CallerTurns, ["assistantReplies"] = AssistantReplies, ["callerWords"] = CallerWords, ["assistantWords"] = AssistantWords,
        ["longestReplyWords"] = LongestReplyWords, ["keysPressed"] = KeysPressed, ["lookups"] = Lookups, ["handOffs"] = HandOffs, ["guardReplaced"] = GuardReplaced,
        ["cutOffReplies"] = CutOffReplies, ["interruptions"] = Interruptions, ["failedReplies"] = FailedReplies, ["lowConfidenceTurns"] = LowConfidenceTurns,
        ["averageConfidence"] = AverageConfidence, ["lowestConfidence"] = LowestConfidence, ["averageFirstAudioMs"] = AverageFirstAudioMs, ["slowestFirstAudioMs"] = SlowestFirstAudioMs,
    };
}
