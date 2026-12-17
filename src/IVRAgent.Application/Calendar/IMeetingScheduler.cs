using System.Globalization;

namespace IVRAgent.Application.Calendar;

public interface IMeetingScheduler
{
    bool Available { get; }
    string TimeZoneId { get; }
    string Today();
    string Days();
    Task<SlotAnswer> CheckAsync(string? day, string? time, string? part, CancellationToken ct);
    Task<bool> BookAsync(string meetingRef, CancellationToken ct);
    string Say(DateTimeOffset moment);
}

public sealed record SlotAnswer(bool Ok, bool Accepted, string Reason, SlotChoice? Slot, IReadOnlyList<SlotChoice> Proposals, string? Error = null)
{
    public static SlotAnswer Failed(string error) => new(false, false, "", null, [], error);
}

public sealed record SlotChoice(DateTimeOffset Start, DateTimeOffset End, string Says, string Day, string Time);
