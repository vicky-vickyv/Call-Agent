using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using IVRAgent.Domain.Entities.IvrAgent;
using IVRAgent.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Dashboard;

public sealed class DashboardHistoryReader : IDashboardHistoryReader
{
    private readonly IDbContextFactory<IvrAgentDbContext> _dbFactory;
    private readonly CallHistoryOptions _options;
    private readonly LeadsOptions _leads;
    private readonly ILogger<DashboardHistoryReader> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DashboardHistory? _cached;
    private DateTimeOffset _cachedAt;
    private DateTimeOffset _cachedFrom;
    private DateTimeOffset _cachedTo;

    public DashboardHistoryReader(IDbContextFactory<IvrAgentDbContext> dbFactory, IOptions<AgentOptions> options, ILogger<DashboardHistoryReader> logger)
    {
        _dbFactory = dbFactory;
        _options = options.Value.CallHistory;
        _leads = options.Value.Leads;
        _logger = logger;
    }

    public bool Enabled => _options.Enabled;

    public async Task<DashboardHistory> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (!Enabled) return DashboardHistory.Unavailable("Call history storage is not configured.");
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is not null && _cachedFrom == from && _cachedTo == to && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromSeconds(10))
                return _cached;
            _cached = await ReadUncachedAsync(from, to, ct);
            _cachedFrom = from;
            _cachedTo = to;
            _cachedAt = DateTimeOffset.UtcNow;
            return _cached;
        }
        finally { _gate.Release(); }
    }

    private async Task<DashboardHistory> ReadUncachedAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var rows = await db.CallHistories.AsNoTracking()
                .Where(c => c.StartedAt >= from && c.StartedAt <= to)
                .OrderByDescending(c => c.StartedAt)
                .ToListAsync(ct);

            var totals = BuildTotals(rows);
            var daily = rows
                .GroupBy(c => c.StartedAt.Date)
                .OrderBy(g => g.Key)
                .Select(g => (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?>
                {
                    ["Day"] = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["Total"] = g.Count().ToString(CultureInfo.InvariantCulture),
                    ["Incoming"] = g.Count(IsInbound).ToString(CultureInfo.InvariantCulture),
                    ["Completed"] = g.Count(IsCompleted).ToString(CultureInfo.InvariantCulture),
                })
                .ToList();
            var hourly = rows
                .GroupBy(c => c.StartedAt.Hour)
                .OrderBy(g => g.Key)
                .Select(g => (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?>
                {
                    ["Hour"] = g.Key.ToString(CultureInfo.InvariantCulture),
                    ["Total"] = g.Count().ToString(CultureInfo.InvariantCulture),
                })
                .ToList();
            var calls = rows.Take(500).Select(ToCallRow).ToList();
            return new DashboardHistory(true, null, totals, daily, hourly, calls);
        }
        catch (Exception)
        {
            return DashboardHistory.Unavailable("Call history query failed.");
        }
    }

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        if (!Enabled) return false;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            _ = await db.CallHistories.AsNoTracking().Select(c => c.CallHistoryId).FirstOrDefaultAsync(ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<StoredCallDelete> DeleteStoredAsync(string callSid, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(callSid) || callSid.Length > 64)
            return StoredCallDelete.Nothing;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var history = await db.CallHistories.Where(c => c.CallSid == callSid).ExecuteDeleteAsync(ct);
                var requests = await db.AgentRequests.Where(r => r.CallSid == callSid).ExecuteDeleteAsync(ct);
                var leads = await DeleteLeadsAsync(db, callSid, ct);
                await tx.CommitAsync(ct);
                _cached = null;
                return StoredCallDelete.Done(history + requests + leads > 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "CALL HISTORY delete rolled back for {CallSid}", callSid);
                try { await tx.RollbackAsync(CancellationToken.None); }
                catch (Exception rollback) when (rollback is not OperationCanceledException) { /* the dispose rolls it back */ }
                return StoredCallDelete.Failed("The call could not be deleted.");
            }
        }
        finally { _gate.Release(); }
    }

    // The lead mark has no foreign key. An empty table setting means leads are not stored. A configured table that cannot be
    // deleted fails the whole transaction, so the history row is not removed on its own.
    private async Task<int> DeleteLeadsAsync(IvrAgentDbContext db, string callSid, CancellationToken ct)
    {
        var table = _leads.Table?.Trim() ?? "";
        if (!SqlGuard.IsTableName(table))
            return 0;
        return await db.Database.ExecuteSqlRawAsync($"DELETE FROM {SqlGuard.QuoteTable(table)} WHERE CallSid = {{0}}", new object[] { callSid }, ct);
    }

    public async Task<IReadOnlyDictionary<string, string?>?> FindCallAsync(string callSid, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(callSid) || callSid.Length > 64) return null;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var row = await db.CallHistories.AsNoTracking()
                .Where(c => c.CallSid == callSid)
                .OrderByDescending(c => c.StartedAt)
                .FirstOrDefaultAsync(ct);
            return row is null ? null : ToDetailRow(row);
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, string?> BuildTotals(IReadOnlyList<CallHistory> rows)
    {
        var durations = rows.Select(Duration).Where(d => d.HasValue).Select(d => (double)d!.Value).ToList();
        return new Dictionary<string, string?>
        {
            ["Total"] = rows.Count.ToString(CultureInfo.InvariantCulture),
            ["Incoming"] = rows.Count(IsInbound).ToString(CultureInfo.InvariantCulture),
            ["Outgoing"] = rows.Count(IsOutbound).ToString(CultureInfo.InvariantCulture),
            ["Completed"] = rows.Count(IsCompleted).ToString(CultureInfo.InvariantCulture),
            ["Missed"] = rows.Count(c => Status(c) is "busy" or "no-answer").ToString(CultureInfo.InvariantCulture),
            ["Failed"] = rows.Count(c => Status(c) is "failed" or "canceled").ToString(CultureInfo.InvariantCulture),
            ["AiHandled"] = rows.Count(c => c.Replies > 0).ToString(CultureInfo.InvariantCulture),
            ["ExistingCustomers"] = rows.Count(c => c.CallerKnown).ToString(CultureInfo.InvariantCulture),
            ["RequestsCaptured"] = rows.Count(c => c.RequestSaved).ToString(CultureInfo.InvariantCulture),
            ["AvgDuration"] = durations.Count == 0 ? null : durations.Average().ToString(CultureInfo.InvariantCulture),
            ["TotalSeconds"] = durations.Count == 0 ? null : durations.Sum().ToString(CultureInfo.InvariantCulture),
        };
    }

    private static IReadOnlyDictionary<string, string?> ToCallRow(CallHistory c) => new Dictionary<string, string?>
    {
        ["CallSid"] = c.CallSid,
        ["CallerNumber"] = c.CallerNumber,
        ["Direction"] = c.Direction,
        ["Flow"] = c.Flow,
        ["Persona"] = c.Persona,
        ["StartedAt"] = c.StartedAt.ToString("O", CultureInfo.InvariantCulture),
        ["EndedAt"] = c.EndedAt?.ToString("O", CultureInfo.InvariantCulture),
        ["DurationSeconds"] = Duration(c)?.ToString(CultureInfo.InvariantCulture),
        ["Status"] = Status(c),
        ["EndReason"] = c.EndReason,
        ["RecordingFile"] = c.RecordingFile,
        ["Replies"] = c.Replies.ToString(CultureInfo.InvariantCulture),
        ["Turns"] = c.Turns.ToString(CultureInfo.InvariantCulture),
        ["CallerKnown"] = c.CallerKnown ? "yes" : "no",
        ["Verified"] = c.Verified ? "yes" : "no",
        ["EndFlow"] = c.EndFlow,
        ["MenuChoice"] = c.MenuChoice,
        ["RequestSaved"] = c.RequestSaved ? "yes" : "no",
        ["RequestId"] = c.RequestId,
    };

    private static IReadOnlyDictionary<string, string?> ToDetailRow(CallHistory c)
    {
        var row = (Dictionary<string, string?>)ToCallRow(c);
        row["CalledNumber"] = c.CalledNumber;
        row["FailedCheckpoint"] = c.FailedCheckpoint;
        row["Problems"] = c.Problems.ToString(CultureInfo.InvariantCulture);
        return row;
    }

    private static decimal? Duration(CallHistory c) => IVRAgent.Application.Dashboard.CallLength.Seconds((double?)c.DurationSeconds, c.TwilioDurationSeconds) is { } s ? (decimal)s : null;
    private static bool IsInbound(CallHistory c) => c.Direction?.Contains("inbound", StringComparison.OrdinalIgnoreCase) == true;
    private static bool IsOutbound(CallHistory c) => c.Direction?.Contains("outbound", StringComparison.OrdinalIgnoreCase) == true;
    private static bool IsCompleted(CallHistory c) => Status(c) == "completed";
    private static string Status(CallHistory c) => IVRAgent.Application.Dashboard.CallEndReasons.Status(c.TwilioStatus, c.EndedAt is not null, c.EndReason);
}
