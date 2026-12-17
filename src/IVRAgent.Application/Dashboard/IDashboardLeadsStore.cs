namespace IVRAgent.Application.Dashboard;

public sealed record LeadDto(string CallSid, string Status, string? HandledBy, string? Note, string? UpdatedAt);

public sealed record LeadReadResult(bool Available, string? Reason, IReadOnlyList<LeadDto> Leads);

public sealed record LeadSaveResult(LeadDto? Row, string? Error, bool Invalid);

// The column a person chose for a call (the table of Agent:Leads:Table). A call with no row is New on the board.
public interface IDashboardLeadsStore
{
    Task<LeadReadResult> ReadAsync(CancellationToken ct);
    Task<LeadSaveResult> SaveAsync(string? callSid, string? status, string handledBy, CancellationToken ct);
}
