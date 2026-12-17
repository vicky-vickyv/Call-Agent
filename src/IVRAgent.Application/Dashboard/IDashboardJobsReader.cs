namespace IVRAgent.Application.Dashboard;

public sealed record DashboardJobDto(string? CallSid, string? Stage, string? Status, int Attempts, string? Error);

public sealed record DashboardJobsResult(bool Available, string? Reason, IReadOnlyList<DashboardJobDto> Jobs);

public interface IDashboardJobsReader
{
    Task<DashboardJobsResult> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}
