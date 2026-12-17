using System.Globalization;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// Which calls are worth any after-call work that costs money (a second transcript, a review): one place, so that every stage agrees. A call is not worth it when it ended without a
// conversation (declined, could not start, out of credit), was made from the dev phone while tests are not reviewed, was shorter than the minimum, or the caller said nothing.
public sealed class ReviewGate
{
    private static readonly string[] NotConversations = ["declined", "could not start", "credit"];
    private readonly PostCallAnalysisOptions _options;

    public ReviewGate(IOptions<AgentOptions> options) => _options = options.Value.PostCall.Analysis;

    // Why the call is not worth it, or null
    public string? WhyNot(CallRecord record)
    {
        var endedBy = CallHistoryRow.EndedBy(record.EndReason);
        if (NotConversations.Contains(endedBy))
            return $"the call ended as {endedBy}: there was no conversation";
        if (record.WebPhone is not null && !_options.ReviewDevPhoneCalls)
            return "the call was made from the dev phone and tests are not reviewed (Agent:PostCall:Analysis:ReviewDevPhoneCalls)";
        // the call's own length, not the first audio stream's: a caller who presses a key during the greeting and then talks to a person for ten minutes is not a short call
        var seconds = record.Length() ?? (record.Transcript.Count == 0 ? 0 : record.Transcript.Max(t => t.AtMs) / 1000.0);
        if (seconds < _options.MinCallSeconds)
            return $"the call lasted {seconds.ToString("0.#", CultureInfo.InvariantCulture)} s, less than {_options.MinCallSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s";
        // a caller who only pressed keys (or said nothing) has nothing to review, unless a person answered the transfer: that part has its own review
        if (ConversationStats.SpokenWords(record) == 0 && record.Transfer?.Outcome != "completed")
            return record.Transcript.Any(ConversationStats.IsKeyLine) ? "the caller only pressed keys and said nothing" : "the caller said nothing";
        return null;
    }
}
