namespace IVRAgent.Application.Dashboard;

public sealed record DashboardMeetingDto(
    string? Ref, string? Kind, string? Status, string? SyncStatus, string? SyncError, string? Title, string? Person, string? Organisation,
    string? Phone, string? Said, string? StartsAt, string? EndsAt, string? TimeZone, string? CreatedAt, string? CallSid, string? EventUrl);

public sealed record DashboardMeetingsResult(bool Available, string? Reason, IReadOnlyList<DashboardMeetingDto> Meetings);

public interface IDashboardMeetingsReader
{
    Task<DashboardMeetingsResult> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}
