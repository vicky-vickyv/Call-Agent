namespace IVRAgent.Application.Dashboard;

public sealed record DashboardHistory(
    bool Available,
    string? Error,
    IReadOnlyDictionary<string, string?>? Totals,
    IReadOnlyList<IReadOnlyDictionary<string, string?>> Daily,
    IReadOnlyList<IReadOnlyDictionary<string, string?>> Hourly,
    IReadOnlyList<IReadOnlyDictionary<string, string?>> Calls)
{
    public static DashboardHistory Unavailable(string error) => new(false, error, null, [], [], []);
}

public sealed record HealthItem(string Status, string Detail);

public sealed record DashboardHealthSnapshot(
    DateTimeOffset GeneratedAt,
    HealthItem Twilio,
    HealthItem OpenAi,
    HealthItem Database,
    string MediaStreamStatus,
    string MediaStreamDetail);

public interface IDashboardHistoryReader
{
    bool Enabled { get; }
    Task<DashboardHistory> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
    Task<bool> PingAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<string, string?>?> FindCallAsync(string callSid, CancellationToken ct);

    // Removes the stored row for one finished call in one transaction. Rows the database cascades (turns, steps, review, jobs)
    // go with it, and so do the saved request and the lead mark. Appointments are left as they are.
    // Committed is false when the transaction was rolled back. Removed is false when there was nothing to delete.
    Task<StoredCallDelete> DeleteStoredAsync(string callSid, CancellationToken ct);
}

// Committed: the transaction finished (or there was nothing to run). Removed: at least one row was deleted. Error: set only when the delete was rolled back.
public sealed record StoredCallDelete(bool Committed, bool Removed, string? Error)
{
    public static StoredCallDelete Nothing { get; } = new(true, false, null);
    public static StoredCallDelete Done(bool removed) => new(true, removed, null);
    public static StoredCallDelete Failed(string error) => new(false, false, error);
}

public interface IDashboardHealthMonitor
{
    Task<DashboardHealthSnapshot> GetAsync(CancellationToken ct);
}
