using Microsoft.Extensions.Hosting;
using System.Globalization;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// Deletes what has outlived its retention, once a day (and shortly after start-up). It runs apart from the calls, a failure is logged and never reaches one, and a rule that is wrong is
// refused with the reason instead of being run.
public sealed class RetentionSweeper : BackgroundService
{
    private readonly IDataAccess _data;
    private readonly RetentionOptions _options;
    private readonly string _connection;
    private readonly ILogger<RetentionSweeper> _logger;
    private readonly TimeProvider _clock;

    public RetentionSweeper(IDataAccess data, IOptions<AgentOptions> options, ILogger<RetentionSweeper> logger, TimeProvider? clock = null)
    {
        _data = data;
        _options = options.Value.Retention;
        _connection = options.Value.CallHistory.Connection;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    // The rules that can run, and the reason for each that cannot
    public (IReadOnlyList<RetentionRule> Valid, IReadOnlyList<string> Problems) Rules()
    {
        var valid = new List<RetentionRule>();
        var problems = new List<string>();
        foreach (var rule in _options.Rules)
        {
            var name = string.IsNullOrWhiteSpace(rule.Name) ? rule.Table : rule.Name;
            if (!SqlGuard.IsTableName(rule.Table))
                problems.Add($"{name}: \"{rule.Table}\" is not a plain table name");
            else if (!SqlGuard.IsIdentifier(rule.DateColumn))
                problems.Add($"{name}: \"{rule.DateColumn}\" is not a plain column name");
            else if (rule.Days < 1)
                problems.Add($"{name}: Days must be 1 or more (a rule that keeps for ever is simply left out)");
            else
                valid.Add(rule);
        }
        return (valid, problems);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var (valid, problems) = Rules();
        foreach (var problem in problems)
            _logger.LogWarning("RETENTION rule refused: {Problem}", problem);
        if (!_options.Enabled || valid.Count == 0)
        {
            _logger.LogInformation("RETENTION nothing is deleted by this ({Why})", !_options.Enabled ? "switched off" : "no rules");
            return;
        }
        _logger.LogInformation("RETENTION {Count} rule(s): {Rules}; every {Hours} h{Dry}", valid.Count, string.Join(", ", valid.Select(r => $"{r.Name} {r.Days} d")), _options.RunEveryHours, _options.DryRun ? " (DRY RUN: counting only)" : "");

        try { await Task.Delay(TimeSpan.FromMinutes(Math.Max(0, _options.StartAfterMinutes)), stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "RETENTION a run failed: it tries again at the next one");
            }
            try { await Task.Delay(TimeSpan.FromHours(Math.Max(1, _options.RunEveryHours)), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    // One pass over every rule. Returns how many rows were deleted (or, in a dry run, would be). Public for the tests.
    public async Task<long> RunOnceAsync(CancellationToken ct)
    {
        long total = 0;
        foreach (var rule in Rules().Valid)
        {
            ct.ThrowIfCancellationRequested();
            var before = _clock.GetUtcNow() - TimeSpan.FromDays(rule.Days);
            var count = _options.DryRun ? await CountAsync(rule, before, ct) : await DeleteAsync(rule, before, ct);
            if (count > 0)
                _logger.LogInformation("RETENTION {Rule}: {Verb} {Count} row(s) older than {Days} days", rule.Name, _options.DryRun ? "would delete" : "deleted", count, rule.Days);
            total += count;
        }
        return total;
    }

    private async Task<long> DeleteAsync(RetentionRule rule, DateTimeOffset before, CancellationToken ct)
    {
        long deleted = 0;
        for (var batch = 0; batch < Math.Max(1, _options.MaxBatchesPerRule); batch++)
        {
            var result = await _data.DeleteOlderAsync(_connection, rule.Table, rule.DateColumn, before, Math.Clamp(_options.BatchSize, 1, 5000), "retention", ct);
            if (!result.Ok)
            {
                _logger.LogWarning("RETENTION {Rule}: stopped after {Deleted} row(s): {Error}", rule.Name, deleted, result.Error);
                break;
            }
            deleted += result.Rows;
            if (result.Rows < Math.Clamp(_options.BatchSize, 1, 5000))
                break;
        }
        return deleted;
    }

    private async Task<long> CountAsync(RetentionRule rule, DateTimeOffset before, CancellationToken ct)
    {
        var found = await _data.QueryAsync(new DataQuery("retention count", _connection,
            $"SELECT COUNT_BIG(*) AS N FROM {SqlGuard.QuoteTable(rule.Table)} WHERE [{rule.DateColumn}] < @before", 1, 30),
            new Dictionary<string, string?> { ["before"] = before.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture) }, "retention", ct);
        return found.Ok && found.Rows.Count > 0 && long.TryParse(found.Rows[0].GetValueOrDefault("N"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }
}
