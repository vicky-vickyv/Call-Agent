using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Voice.Calls;

public sealed record StageStatus(string Stage, string Status, int Attempts, string? WaitingFor, string? LastError, string? Reason);

// idle: nothing has been started for the call | running: a stage is pending or running | failed: a stage gave up (see Error) | skipped: the chain finished and the review did not apply (Reason)
// | done: the call has been reviewed
public sealed record RunStatus(string State, IReadOnlyList<StageStatus> Stages, string? Error, string? Reason);

public enum StartResult { Started, AlreadyRunning, AlreadyDone, NoCall, NotSetUp }

// Starts the after-call chain for a call that is already in the call history, by the same jobs the call's end makes, and says how far it has got. The worker does the work; this only
// makes (or, after a failure, re-arms) the job of the first stage that is not finished, so asking twice is harmless. It exists so that the after-call phase can be run and tried on
// a call that has already ended (an operator's "analyse this call"), without a call.
public sealed class PostCallRunner
{
    private readonly PostCallJobs _jobs;
    private readonly IReadOnlyDictionary<string, IPostCallStage> _stages;
    private readonly IDataAccess _data;
    private readonly AgentOptions _agent;
    private readonly ILogger<PostCallRunner> _logger;

    public PostCallRunner(PostCallJobs jobs, IEnumerable<IPostCallStage> stages, IDataAccess data, IOptions<AgentOptions> options, ILogger<PostCallRunner> logger)
    {
        _jobs = jobs;
        _stages = stages.ToDictionary(s => s.Name, StringComparer.Ordinal);
        _data = data;
        _agent = options.Value;
        _logger = logger;
    }

    public bool Enabled => _jobs.Active;

    // The stages of the chain that are on, in order, from the first
    public IReadOnlyList<string> Chain()
    {
        var chain = new List<string>();
        var next = PostCallStageNames.Inputs;
        for (var hops = 0; next is not null && hops < 10 && _stages.TryGetValue(next, out var stage); hops++)
        {
            if (stage.Enabled)
                chain.Add(next);
            next = stage.Next;
        }
        return chain;
    }

    public async Task<StartResult> StartAsync(string callSid, CancellationToken ct)
    {
        if (!_jobs.Active)
            return StartResult.NotSetUp;
        var sid = callSid.Trim();
        if (!await HasHistoryRowAsync(sid, ct))
            return StartResult.NoCall;

        var chain = Chain();
        for (var i = 0; i < chain.Count; i++)
        {
            var job = await _jobs.FindAsync(sid, chain[i], ct);
            if (job is null)
            {
                await _jobs.EnsureAsync(sid, ct, chain[i]);
                _logger.LogInformation("POSTCALL [{Tag}] {Stage} job made on request", CallTrace.Tag(sid), chain[i]);
                return StartResult.Started;
            }
            switch (job.Status)
            {
                case PostCallStatus.Done or PostCallStatus.Skipped:
                    continue;
                case PostCallStatus.Failed:
                    await RearmAsync(job, ct);
                    return StartResult.Started;
                default:
                    return StartResult.AlreadyRunning;   // pending or running: the worker has it
            }
        }
        return StartResult.AlreadyDone;   // every stage has finished
    }

    public async Task<RunStatus> StatusAsync(string callSid, bool reviewed, CancellationToken ct)
    {
        var sid = callSid.Trim();
        var stages = new List<StageStatus>();
        foreach (var name in Chain())
            if (await _jobs.FindAsync(sid, name, ct) is { } job)
                stages.Add(new StageStatus(job.Stage, job.Status, job.Attempts, job.WaitingFor, job.LastError, SkippedReason(job.Result)));

        if (reviewed)
            return new RunStatus("done", stages, null, null);
        if (stages.FirstOrDefault(s => s.Status == PostCallStatus.Failed) is { } failed)
            return new RunStatus("failed", stages, failed.LastError ?? "a stage failed", null);
        if (stages.Any(s => s.Status is PostCallStatus.Pending or PostCallStatus.Running))
            return new RunStatus("running", stages, null, null);
        // every job that exists is finished: if the last stage of the chain was skipped, the call was not reviewed, and why
        if (Chain() is { Count: > 0 } chain && stages.FirstOrDefault(s => s.Stage == chain[^1]) is { Status: PostCallStatus.Skipped } last)
            return new RunStatus("skipped", stages, null, last.Reason);
        if (stages.Count > 0 && stages.FirstOrDefault(s => s.Status == PostCallStatus.Skipped && s.Reason is not null) is { } any)
            return new RunStatus("skipped", stages, null, any.Reason);
        return new RunStatus("idle", stages, null, null);
    }

    // A failed job given a fresh start: pending at once with no attempts used
    private async Task RearmAsync(PostCallJob job, CancellationToken ct)
    {
        var now = _jobs.Now.UtcDateTime;
        var set = new Dictionary<string, object?>
        {
            ["Status"] = PostCallStatus.Pending, ["Attempts"] = 0, ["LastError"] = null, ["CompletedAt"] = null, ["NextAttemptAt"] = now, ["UpdatedAt"] = now, ["Revision"] = new Increment(),
        };
        var where = new Dictionary<string, object?> { ["PostCallJobId"] = job.Id, ["Status"] = PostCallStatus.Failed };
        var result = await _data.UpdateWhereAsync(_jobs.Connection, _jobs.Table, set, where, CallTrace.Tag(job.CallSid), ct);
        if (result.Ok && result.Rows == 1)
        {
            _logger.LogInformation("POSTCALL [{Tag}] {Stage} job started again on request", CallTrace.Tag(job.CallSid), job.Stage);
            _jobs.NotifyCreated();
        }
    }

    private async Task<bool> HasHistoryRowAsync(string sid, CancellationToken ct)
    {
        var table = _agent.CallHistory.Table;
        if (!SqlGuard.IsTableName(table))
            return false;
        var found = await _data.QueryAsync(new DataQuery("call exists", _jobs.Connection, $"SELECT TOP (1) CallSid FROM {SqlGuard.QuoteTable(table)} WHERE CallSid = @sid", 1, 5),
            new Dictionary<string, string?> { ["sid"] = sid }, CallTrace.Tag(sid), ct);
        return found.Ok && found.Rows.Count > 0;
    }

    // A skipped stage's job result is {"skipped": "why"}
    private static string? SkippedReason(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return null;
        try { return JsonNode.Parse(result)?["skipped"]?.GetValue<string>(); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }
}
