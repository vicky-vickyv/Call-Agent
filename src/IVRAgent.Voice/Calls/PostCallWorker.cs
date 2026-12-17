using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;

namespace IVRAgent.Voice.Calls;

// Runs the post-call jobs. It looks for due jobs every PollSeconds (and at once when one is made), claims them one at a time, runs their stage, and records how it went:
// finished, still waiting for an input, or failed (tried again after a back-off, up to MaxAttempts). While a stage runs the worker renews the job's lease in the background; if
// another worker has taken the job over, the stage is cancelled and nothing more is written to it. On shutdown the job being run goes back to pending without costing an attempt.
// At start-up, and every BackfillEveryMinutes, it makes the jobs that are missing for calls this instance has the record of. It runs apart from the calls: its own thread,
// its own short database timeouts, nothing shared with a call but the files the calls have finished. A failure is logged and never reaches a call.
public sealed class PostCallWorker : BackgroundService
{
    private readonly PostCallJobs _jobs;
    private readonly Dictionary<string, IPostCallStage> _stages;
    private readonly CallStore _calls;
    private readonly RecordingStore? _recordings;
    private readonly PostCallOptions _options;
    private readonly ILogger<PostCallWorker> _logger;
    private readonly SemaphoreSlim _wake = new(0, 1);

    // workerId: for tests; every running worker has its own. recordings: our own recording of a call goes when Twilio's whole-call recording replaces it (null: nothing is deleted)
    public PostCallWorker(PostCallJobs jobs, IEnumerable<IPostCallStage> stages, CallStore calls, IOptions<AgentOptions> options, ILogger<PostCallWorker> logger, string? workerId = null,
        RecordingStore? recordings = null)
    {
        _jobs = jobs;
        _stages = stages.ToDictionary(s => s.Name, StringComparer.Ordinal);
        _calls = calls;
        _recordings = recordings;
        _options = options.Value.PostCall;
        _logger = logger;
        var made = $"{System.Environment.MachineName}:{System.Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";
        WorkerId = workerId ?? (made.Length <= 100 ? made : made[^100..]);
        _jobs.Created += Wake;
    }

    // This running worker: the machine, the process and a random part. Written to LockedBy of the jobs it holds.
    public string WorkerId { get; }

    public override void Dispose()
    {
        _jobs.Created -= Wake;
        base.Dispose();
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* it is already going to look */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_jobs.Active)
        {
            _logger.LogInformation("POSTCALL no jobs are made or run: {Why}", _jobs.Problem);
            return;
        }
        _logger.LogInformation("POSTCALL worker {Worker} runs the {Stages} jobs of the {Environment} environment (every {Poll} s, lease {Lease} s, up to {Max} attempts)",
            WorkerId, string.Join(", ", _stages.Keys), _jobs.Environment, _options.PollSeconds, _options.LeaseSeconds, _options.MaxAttempts);

        var nextBackfill = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            var ran = 0;
            try
            {
                if (_jobs.Now >= nextBackfill)
                {
                    nextBackfill = _jobs.Now + TimeSpan.FromMinutes(Math.Max(1, _options.BackfillEveryMinutes));
                    await BackfillAsync(stoppingToken);
                }
                ran = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "POSTCALL a round of the worker failed: it looks again");
            }

            if (ran >= Math.Max(1, _options.BatchSize))
                continue;   // there may be more
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, _options.PollSeconds)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        _logger.LogInformation("POSTCALL worker {Worker} stopped", WorkerId);
    }

    // One round: the due jobs, oldest first. Returns how many were run. Public for the tests.
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (!_jobs.Active)
            return 0;
        var ran = 0;
        foreach (var job in await _jobs.DueAsync(_stages.Keys.ToList(), _options.BatchSize, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!_stages.TryGetValue(job.Stage, out var stage))
                continue;
            if (await _jobs.ClaimAsync(job, WorkerId, ct) is not { } lease)
                continue;   // another worker was first
            await RunJobAsync(stage, lease, ct);
            ran++;
        }
        return ran;
    }

    // The calls of the last BackfillMaxAgeHours (and not before BackfillFromUtc) that the call history has and that have no job yet, made. Only calls this instance has the record of:
    // another instance's calls in a shared database are its own to make. Safe to repeat: one job per call and stage. Returns how many it made. Public for the tests.
    public async Task<int> BackfillAsync(CancellationToken ct)
    {
        if (!_jobs.Active)
            return 0;
        var from = _jobs.Now - TimeSpan.FromHours(Math.Max(1, _options.BackfillMaxAgeHours));
        if (_options.BackfillFromUtc is { } floor && floor > from)
            from = floor;

        int made = 0, others = 0;
        foreach (var sid in await _jobs.MissingAsync(from, _options.BackfillBatchSize, ct))
        {
            if (_calls.WasDeleted(sid) || !_calls.Knows(sid))
            {
                others++;
                continue;
            }
            if (await _jobs.EnsureAsync(sid, ct))
                made++;
        }
        if (made > 0)
            _logger.LogInformation("POSTCALL the sweep made {Count} missing job(s) ({Others} call(s) of another instance left alone)", made, others);
        return made;
    }

    private async Task RunJobAsync(IPostCallStage stage, PostCallLease lease, CancellationToken ct)
    {
        var tag = CallTrace.Tag(lease.Job.CallSid);
        if (_calls.WasDeleted(lease.Job.CallSid))
        {
            _logger.LogInformation("POSTCALL [{Tag}] {Stage} job not run: an operator deleted this call", tag, lease.Job.Stage);
            return;
        }
        var now = _jobs.Now;
        var context = new PostCallStageContext
        {
            Job = lease.Job,
            Now = now,
            WaitExpired = lease.Job.WaitUntil is { } until && now >= until,
            RenewLease = async token => await _jobs.RenewAsync(lease, token) != PostCallWrite.Lost,
        };

        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);   // cancelled by a shutdown, or when the lease is lost
        using var stopBeat = new CancellationTokenSource();
        var beat = Task.Run(() => HeartbeatAsync(lease, run, stopBeat.Token));
        PostCallStageResult? result = null;
        Exception? error = null;
        try
        {
            result = await stage.RunAsync(context, run.Token);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            // a shutdown or a lost lease: told below
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            stopBeat.Cancel();
            try { await beat; } catch { /* the heartbeat reports for itself */ }
        }

        using var writing = new CancellationTokenSource(TimeSpan.FromSeconds(15));   // the outcome is written even when a shutdown has begun, but not for ever
        if (lease.Lost)
        {
            _logger.LogWarning("POSTCALL [{Tag}] the {Stage} job was taken over by another worker while this one ran it: its outcome is dropped", tag, lease.Job.Stage);
            return;
        }
        if (result is null && error is null)   // cancelled: the worker is stopping
        {
            await _jobs.ReleaseAsync(lease, writing.Token);
            _logger.LogInformation("POSTCALL [{Tag}] the {Stage} job was given back: the worker is stopping", tag, lease.Job.Stage);
            return;
        }
        if (error is not null)
        {
            await FailAsync(lease, tag, $"{error.GetType().Name}: {error.Message}", writing.Token);
            return;
        }

        switch (result!.Kind)
        {
            case PostCallStageKind.Done:
            case PostCallStageKind.Skipped:
                var status = result.Kind == PostCallStageKind.Done ? PostCallStatus.Done : PostCallStatus.Skipped;
                if (await _jobs.CompleteAsync(lease, status, result.Json, writing.Token) == PostCallWrite.Applied)
                {
                    _logger.LogInformation("POSTCALL [{Tag}] {Stage} job {Status}", tag, lease.Job.Stage, status);
                    // the next stage of the chain gets its job once this one is done or does not apply (a stage that is off is passed over); a stage that finds the call not worth any
                    // later stage ends the chain
                    if (result.EndsChain || !await ChainAsync(stage, lease.Job.CallSid, writing.Token))
                        Finished(lease.Job.CallSid, tag);
                }
                break;

            case PostCallStageKind.Waiting when context.WaitExpired:
                await FailAsync(lease, tag, $"the stage kept waiting for {result.WaitingFor} after the time allowed for it", writing.Token);
                break;

            case PostCallStageKind.Waiting:
                var waitUntil = lease.Job.WaitUntil ?? now + TimeSpan.FromMinutes(Math.Max(1, _options.MaxInputWaitMinutes));
                var next = now + (result.RetryAfter ?? TimeSpan.FromSeconds(Math.Max(1, _options.WaitRetrySeconds)));
                if (next > waitUntil)
                    next = waitUntil;   // the last look is at the end of the wait
                if (await _jobs.WaitAsync(lease, result.WaitingFor ?? "an input", waitUntil, next, writing.Token) == PostCallWrite.Applied && lease.Job.WaitUntil is null)
                    _logger.LogInformation("POSTCALL [{Tag}] {Stage} job is waiting for {Waiting} (up to {Minutes} min)", tag, lease.Job.Stage, result.WaitingFor, _options.MaxInputWaitMinutes);
                break;
        }
    }

    // True: a later stage got its job; false: the chain is over for this call
    private async Task<bool> ChainAsync(IPostCallStage stage, string callSid, CancellationToken ct)
    {
        if (_calls.WasDeleted(callSid))
            return false;
        var next = stage.Next;
        for (var hops = 0; next is not null && hops < 10 && _stages.TryGetValue(next, out var following); hops++)
        {
            if (following.Enabled)
            {
                await _jobs.EnsureAsync(callSid, ct, next);
                return true;
            }
            next = following.Next;
        }
        return false;
    }

    // The call's after-call work is over (nothing reads our own recording after it): ours goes when Twilio's recording of the whole call is kept and placed. A failure is logged only.
    private void Finished(string callSid, string tag)
    {
        if (_recordings is null || _calls.WasDeleted(callSid))
            return;
        try
        {
            _recordings.DropOwnWhenWholeKept(_calls.Snapshot(callSid), callSid);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("POSTCALL [{Tag}] our own recording could not be cleared after the whole-call recording: {Error}", tag, ex.Message);
        }
    }

    private async Task FailAsync(PostCallLease lease, string tag, string error, CancellationToken ct)
    {
        var failure = await _jobs.FailAsync(lease, error, ct);
        if (failure.Write != PostCallWrite.Applied)
            return;
        if (failure.GivenUp)
            _logger.LogError("POSTCALL [{Tag}] {Stage} job FAILED for good after {Attempts} attempt(s): {Error}", tag, lease.Job.Stage, failure.Attempts, error);
        else
            _logger.LogWarning("POSTCALL [{Tag}] {Stage} job failed (attempt {Attempts} of {Max}), next try at {Next:HH:mm:ss}: {Error}", tag, lease.Job.Stage, failure.Attempts, _options.MaxAttempts,
                failure.NextAttemptAt?.LocalDateTime, error);
    }

    // Renews the lease while the stage runs. When the job is no longer ours the stage is cancelled.
    private async Task HeartbeatAsync(PostCallLease lease, CancellationTokenSource run, CancellationToken stop)
    {
        var every = _options.RenewEveryMs > 0 ? TimeSpan.FromMilliseconds(_options.RenewEveryMs) : TimeSpan.FromSeconds(Math.Max(1, _options.LeaseSeconds) / 3.0);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(every, stop);
                if (await _jobs.RenewAsync(lease, CancellationToken.None) == PostCallWrite.Lost)
                {
                    try { run.Cancel(); } catch (ObjectDisposedException) { /* the run is over */ }
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the stage is over
        }
    }
}
