using System.Globalization;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Options;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Voice.Calls;

public static class PostCallStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

// The environments a job can belong to. A worker only touches the jobs of its own, so a development server and a PC that share a database leave each other's calls alone.
public static class PostCallEnvironments
{
    public const string Local = "local";
    public const string Development = "development";
    public const string Production = "production";

    public static readonly string[] All = [Local, Development, Production];

    // This instance's environment: the setting when it is one of the three, else from the ASP.NET environment (Production is production, Staging is development, anything else is local)
    public static (string? Name, string? Problem) Resolve(string? configured, string? aspNetEnvironment)
    {
        var text = configured?.Trim();
        if (!string.IsNullOrEmpty(text))
            return All.FirstOrDefault(e => e.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } known
                ? (known, null)
                : (null, $"Agent:PostCall:Environment \"{text}\" is not one of {string.Join(", ", All)}");
        if (string.Equals(aspNetEnvironment, "Production", StringComparison.OrdinalIgnoreCase))
            return (Production, null);
        return (string.Equals(aspNetEnvironment, "Staging", StringComparison.OrdinalIgnoreCase) ? Development : Local, null);
    }
}

// One row of the job table
public sealed record PostCallJob(long Id, string CallSid, string Stage, string Environment, string Status, int Attempts, int Revision, DateTimeOffset NextAttemptAt,
    string? LockedBy, DateTimeOffset? LockedUntil, string? LeaseToken, string? WaitingFor, DateTimeOffset? WaitUntil, string? LastError, string? Result,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CompletedAt);

// What a worker holds while it runs a job: the proof (Token) every change it makes must carry. Once another worker has claimed the job the token is no longer the job's and
// the changes are refused (Lost). Job is as it was when claimed (Attempts already counts a lease that ran out).
public sealed class PostCallLease
{
    public required PostCallJob Job { get; init; }
    public required string Token { get; init; }
    public required string Worker { get; init; }
    public DateTimeOffset Until { get; internal set; }
    public volatile bool Lost;
}

public enum PostCallWrite { Applied, Lost, Error }

// What a failed run led to: the job waits for its next attempt, or has been given up
public sealed record PostCallFailure(PostCallWrite Write, bool GivenUp, int Attempts, DateTimeOffset? NextAttemptAt);

// The job table, as a service: makes jobs, finds the ones that are due, claims them, and records how a run went. Rows are read and written with the common executor (the table's
// name is a setting) and every change is conditional, so that two workers cannot both have the same job and a worker whose lease has run out cannot change it. A failure of the
// database is logged and returned as an answer, never thrown at a call. Agent:PostCall: Enabled, Connection, Table, Environment, LeaseSeconds, MaxAttempts, BackoffSeconds ...
public sealed class PostCallJobs
{
    private const int MaxResultChars = 1900;

    private const string Columns =
        "PostCallJobId, CallSid, Stage, Environment, Status, Attempts, Revision, CONVERT(varchar(33), NextAttemptAt, 126) AS NextAttemptAt, LockedBy, " +
        "CONVERT(varchar(33), LockedUntil, 126) AS LockedUntil, LeaseToken, WaitingFor, CONVERT(varchar(33), WaitUntil, 126) AS WaitUntil, LastError, " +
        "CONVERT(varchar(33), CreatedAt, 126) AS CreatedAt, CONVERT(varchar(33), UpdatedAt, 126) AS UpdatedAt, CONVERT(varchar(33), CompletedAt, 126) AS CompletedAt";

    private readonly IDataAccess _data;
    private readonly AgentOptions _agent;
    private readonly PostCallOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private int _warnedBackfill;

    public PostCallJobs(IDataAccess data, IOptions<AgentOptions> options, Microsoft.Extensions.Hosting.IHostEnvironment host, ILogger<PostCallJobs> logger, TimeProvider? clock = null)
    {
        _data = data;
        _agent = options.Value;
        _options = _agent.PostCall;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;

        var (environment, problem) = PostCallEnvironments.Resolve(_options.Environment, host.EnvironmentName);
        Environment = environment ?? "";
        Problem = !_options.Enabled ? "it is switched off (Agent:PostCall:Enabled)"
            : string.IsNullOrWhiteSpace(_options.Table) ? "it has no table (Agent:PostCall:Table)"
            : !SqlGuard.IsTableName(_options.Table) ? $"\"{_options.Table}\" is not a plain table name (Agent:PostCall:Table)"
            : problem;
    }

    // Why no job is made or run here, or null when it works
    public string? Problem { get; }
    public bool Active => Problem is null;

    // local | development | production
    public string Environment { get; }
    public string Table => _options.Table.Trim();
    public string Connection => string.IsNullOrWhiteSpace(_options.Connection) ? _agent.CallHistory.Connection : _options.Connection.Trim();
    public PostCallOptions Options => _options;
    public DateTimeOffset Now => _clock.GetUtcNow();

    // The call history and the jobs are in one database: the call's row and its first job can be saved in one transaction
    public bool SharesTransactionWith(string historyConnection) => string.Equals(Connection, historyConnection, StringComparison.OrdinalIgnoreCase);

    // A job was made: the worker looks for due jobs at once
    public event Action? Created;

    public void NotifyCreated()
    {
        try { Created?.Invoke(); }
        catch (Exception ex) { _logger.LogError(ex, "POSTCALL something that follows a new job failed"); }   // never the concern of whoever made it
    }

    // ── making jobs ───────────────────────────────────────────────────────────

    // The row of a new job, for saving together with the call's row. Due at once: the stage itself waits for what is not there yet.
    public IReadOnlyDictionary<string, object?> NewRow(string callSid, string stage = PostCallStageNames.Inputs)
    {
        var now = Now.UtcDateTime;
        return new Dictionary<string, object?>
        {
            ["CallSid"] = callSid, ["Stage"] = stage, ["Environment"] = Environment, ["Status"] = PostCallStatus.Pending, ["Attempts"] = 0, ["Revision"] = 0,
            ["NextAttemptAt"] = now, ["CreatedAt"] = now, ["UpdatedAt"] = now,
        };
    }

    // The job exists afterwards (made now, or made before: one job per call and stage, so asking twice is harmless). False when it could not be made, for example because
    // the call has no row in the call history yet.
    public async Task<bool> EnsureAsync(string callSid, CancellationToken ct, string stage = PostCallStageNames.Inputs)
    {
        if (!Active || string.IsNullOrWhiteSpace(callSid))
            return false;
        var sid = callSid.Trim();
        if (await ExistsAsync(sid, stage, ct) == true)
            return true;
        var saved = await _data.InsertAsync(Connection, Table, NewRow(sid, stage), Tag(sid), ct);
        if (!saved.Ok)
        {
            if (await ExistsAsync(sid, stage, ct) == true)
                return true;   // another run made it between the look and the insert: the unique key said no
            _logger.LogWarning("POSTCALL [{Tag}] the {Stage} job could not be made: {Error}", CallTrace.Tag(sid), stage, saved.Error);
            return false;
        }
        _logger.LogInformation("POSTCALL [{Tag}] {Stage} job made ({Environment})", CallTrace.Tag(sid), stage, Environment);
        NotifyCreated();
        return true;
    }

    // ── looking ───────────────────────────────────────────────────────────────

    // null: the database could not say
    public async Task<bool?> ExistsAsync(string callSid, string stage, CancellationToken ct)
    {
        var found = await _data.QueryAsync(new DataQuery("post-call job exists", Connection,
            $"SELECT TOP (1) PostCallJobId FROM {SqlGuard.QuoteTable(Table)} WHERE CallSid = @sid AND Stage = @stage", 1, 5),
            new Dictionary<string, string?> { ["sid"] = callSid, ["stage"] = stage }, Tag(callSid), ct);
        return found.Ok ? found.Rows.Count > 0 : null;
    }

    public async Task<PostCallJob?> FindAsync(string callSid, string stage, CancellationToken ct)
    {
        var found = await _data.QueryAsync(new DataQuery("post-call job", Connection,
            $"SELECT TOP (1) {Columns}, Result FROM {SqlGuard.QuoteTable(Table)} WHERE CallSid = @sid AND Stage = @stage", 1, 5),
            new Dictionary<string, string?> { ["sid"] = callSid, ["stage"] = stage }, Tag(callSid), ct);
        return found.Ok && found.Rows.Count > 0 ? ToJob(found.Rows[0]) : null;
    }

    // The jobs of this environment that are due: pending ones whose time has come, and running ones whose lease has run out (a worker died or stopped answering). Oldest first.
    public async Task<IReadOnlyList<PostCallJob>> DueAsync(IReadOnlyCollection<string> stages, int limit, CancellationToken ct)
    {
        var known = stages.Where(s => s.All(c => char.IsAsciiLetterLower(c) || c == '_')).ToList();   // the names go into the query as text: plain names only
        if (!Active || known.Count == 0)
            return [];
        var found = await _data.QueryAsync(new DataQuery("post-call jobs due", Connection,
            $"SELECT TOP ({Math.Clamp(limit, 1, 200)}) {Columns} FROM {SqlGuard.QuoteTable(Table)} " +
            $"WHERE Environment = @environment AND Stage IN ({string.Join(", ", known.Select(s => $"'{s}'"))}) " +
            "AND ((Status = 'pending' AND NextAttemptAt <= @now) OR (Status = 'running' AND LockedUntil <= @now)) ORDER BY NextAttemptAt, PostCallJobId",
            Math.Clamp(limit, 1, 200), 10),
            new Dictionary<string, string?> { ["environment"] = Environment, ["now"] = Text(Now) }, "postcall", ct);
        if (!found.Ok)
        {
            _logger.LogWarning("POSTCALL the due jobs could not be read: {Error}", found.Error);
            return [];
        }
        return found.Rows.Select(ToJob).OfType<PostCallJob>().ToList();
    }

    // Calls of the call history (started at or after from) that have no job of the stage yet, newest first. Needs the call history in the same database.
    public async Task<IReadOnlyList<string>> MissingAsync(DateTimeOffset from, int limit, CancellationToken ct, string stage = PostCallStageNames.Inputs)
    {
        var history = _agent.CallHistory.Table;
        if (!Active || !SqlGuard.IsTableName(history))
            return [];
        if (!SharesTransactionWith(_agent.CallHistory.Connection))
        {
            if (Interlocked.Exchange(ref _warnedBackfill, 1) == 0)
                _logger.LogWarning("POSTCALL the sweep for missing jobs needs the call history and the jobs in one database (Agent:PostCall:Connection): it does not run");
            return [];
        }
        var found = await _data.QueryAsync(new DataQuery("post-call jobs missing", Connection,
            $"SELECT TOP ({Math.Clamp(limit, 1, 1000)}) h.CallSid FROM {SqlGuard.QuoteTable(history)} h WHERE h.StartedAt >= @from " +
            $"AND NOT EXISTS (SELECT 1 FROM {SqlGuard.QuoteTable(Table)} j WHERE j.CallSid = h.CallSid AND j.Stage = @stage) ORDER BY h.StartedAt DESC",
            Math.Clamp(limit, 1, 1000), 15),
            new Dictionary<string, string?> { ["from"] = Text(from) + "Z", ["stage"] = stage }, "postcall", ct);
        if (!found.Ok)
        {
            _logger.LogWarning("POSTCALL the calls without a job could not be read: {Error}", found.Error);
            return [];
        }
        return found.Rows.Select(r => r.TryGetValue("CallSid", out var sid) ? sid : null).OfType<string>().ToList();
    }

    // ── a run ─────────────────────────────────────────────────────────────────

    // Takes a due job for the worker, or null (another worker took it first, or it was given up). The change is conditional on the job being as it was read: the same Revision,
    // so of two workers that read the same job only one gets a row changed. A running job (its lease ran out) costs an attempt; one that has used them all is failed, not run.
    public async Task<PostCallLease?> ClaimAsync(PostCallJob job, string worker, CancellationToken ct)
    {
        var now = Now;
        var reclaim = job.Status == PostCallStatus.Running;
        var attempts = job.Attempts + (reclaim ? 1 : 0);
        var where = new Dictionary<string, object?> { ["PostCallJobId"] = job.Id, ["Revision"] = job.Revision, ["Status"] = job.Status };
        var tag = Tag(job.CallSid);

        if (reclaim && attempts >= Math.Max(1, _options.MaxAttempts))
        {
            var giveUp = new Dictionary<string, object?>
            {
                ["Status"] = PostCallStatus.Failed, ["Attempts"] = attempts, ["CompletedAt"] = now.UtcDateTime, ["UpdatedAt"] = now.UtcDateTime, ["Revision"] = new Increment(),
                ["LastError"] = Clip($"given up: the lease of {job.LockedBy} ran out and {attempts} attempts are used", 380),
                ["LockedBy"] = null, ["LockedUntil"] = null, ["LeaseToken"] = null,
            };
            var gave = await _data.UpdateWhereAsync(Connection, Table, giveUp, where, tag, ct);
            if (gave.Ok && gave.Rows == 1)
                _logger.LogError("POSTCALL [{Tag}] {Stage} job given up: its lease ran out {Attempts} times", CallTrace.Tag(job.CallSid), job.Stage, attempts);
            return null;
        }

        var token = Guid.NewGuid().ToString();
        var until = now + TimeSpan.FromSeconds(Math.Max(1, _options.LeaseSeconds));
        var claim = new Dictionary<string, object?>
        {
            ["Status"] = PostCallStatus.Running, ["LockedBy"] = worker, ["LockedUntil"] = until.UtcDateTime, ["LeaseToken"] = token,
            ["Revision"] = new Increment(), ["UpdatedAt"] = now.UtcDateTime,
        };
        if (reclaim)
        {
            claim["Attempts"] = attempts;
            claim["LastError"] = Clip($"the lease of {job.LockedBy} ran out before it finished", 380);
        }
        var claimed = await _data.UpdateWhereAsync(Connection, Table, claim, where, tag, ct);
        if (!claimed.Ok)
        {
            _logger.LogWarning("POSTCALL [{Tag}] the {Stage} job could not be claimed: {Error}", CallTrace.Tag(job.CallSid), job.Stage, claimed.Error);
            return null;
        }
        if (claimed.Rows == 0)
            return null;   // another worker got there first

        if (reclaim)
            _logger.LogWarning("POSTCALL [{Tag}] {Stage} job taken over from {Previous}, whose lease ran out (attempt {Attempts})", CallTrace.Tag(job.CallSid), job.Stage, job.LockedBy, attempts);
        return new PostCallLease
        {
            Job = job with { Status = PostCallStatus.Running, Attempts = attempts, Revision = job.Revision + 1, LockedBy = worker, LockedUntil = until, LeaseToken = token },
            Token = token, Worker = worker, Until = until,
        };
    }

    // Makes the lease last another LeaseSeconds from now. Lost: another worker has the job, and the holder must stop.
    public async Task<PostCallWrite> RenewAsync(PostCallLease lease, CancellationToken ct)
    {
        var until = Now + TimeSpan.FromSeconds(Math.Max(1, _options.LeaseSeconds));
        var write = await WriteAsync(lease, new Dictionary<string, object?> { ["LockedUntil"] = until.UtcDateTime }, "renewed", ct);
        if (write == PostCallWrite.Applied)
            lease.Until = until;
        return write;
    }

    // The stage finished (done) or does not apply (skipped): the outcome is kept
    public Task<PostCallWrite> CompleteAsync(PostCallLease lease, string status, string? resultJson, CancellationToken ct)
    {
        var now = Now.UtcDateTime;
        return WriteAsync(lease, Released(new Dictionary<string, object?>
        {
            ["Status"] = status == PostCallStatus.Skipped ? PostCallStatus.Skipped : PostCallStatus.Done, ["Result"] = Clip(resultJson, MaxResultChars),
            ["CompletedAt"] = now, ["WaitingFor"] = null, ["WaitUntil"] = null, ["LastError"] = null,
        }), "completed", ct);
    }

    // An input has not arrived: the job stays pending and is looked at again at nextAttempt. Not a failure, and not an attempt.
    public Task<PostCallWrite> WaitAsync(PostCallLease lease, string waitingFor, DateTimeOffset waitUntil, DateTimeOffset nextAttempt, CancellationToken ct) =>
        WriteAsync(lease, Released(new Dictionary<string, object?>
        {
            ["Status"] = PostCallStatus.Pending, ["NextAttemptAt"] = nextAttempt.UtcDateTime, ["WaitingFor"] = Clip(waitingFor, 190), ["WaitUntil"] = waitUntil.UtcDateTime,
        }), "waiting", ct);

    // The run failed: another attempt after the back-off, or, with every attempt used, the job is failed
    public async Task<PostCallFailure> FailAsync(PostCallLease lease, string error, CancellationToken ct)
    {
        var now = Now;
        var attempts = lease.Job.Attempts + 1;
        var givenUp = attempts >= Math.Max(1, _options.MaxAttempts);
        var next = givenUp ? (DateTimeOffset?)null : now + Backoff(attempts);
        var set = Released(new Dictionary<string, object?>
        {
            ["Status"] = givenUp ? PostCallStatus.Failed : PostCallStatus.Pending, ["Attempts"] = attempts, ["LastError"] = Clip(error, 380),
        });
        if (next is { } at)
            set["NextAttemptAt"] = at.UtcDateTime;
        else
            set["CompletedAt"] = now.UtcDateTime;
        var write = await WriteAsync(lease, set, givenUp ? "failed" : "failed, to be tried again", ct);
        return new PostCallFailure(write, givenUp, attempts, next);
    }

    // The worker is stopping: the job goes back to pending at once, without costing an attempt
    public Task<PostCallWrite> ReleaseAsync(PostCallLease lease, CancellationToken ct) =>
        WriteAsync(lease, Released(new Dictionary<string, object?> { ["Status"] = PostCallStatus.Pending, ["NextAttemptAt"] = Now.UtcDateTime }), "released", ct);

    // The wait before attempt number `attempts` + 1: BackoffSeconds, times BackoffFactor for each earlier attempt, never more than BackoffMaxSeconds
    public TimeSpan Backoff(int attempts)
    {
        var seconds = _options.BackoffSeconds * Math.Pow(Math.Max(1, _options.BackoffFactor), Math.Max(0, attempts - 1));
        return TimeSpan.FromSeconds(Math.Min(Math.Max(0, _options.BackoffMaxSeconds), seconds));
    }

    // ── internals ─────────────────────────────────────────────────────────────

    private static Dictionary<string, object?> Released(Dictionary<string, object?> set)
    {
        set["LockedBy"] = null;
        set["LockedUntil"] = null;
        set["LeaseToken"] = null;
        return set;
    }

    // A change by the holder of the lease: it applies only while the job is still running under this lease's token
    private async Task<PostCallWrite> WriteAsync(PostCallLease lease, Dictionary<string, object?> set, string what, CancellationToken ct)
    {
        set["Revision"] = new Increment();
        set["UpdatedAt"] = Now.UtcDateTime;
        var where = new Dictionary<string, object?> { ["PostCallJobId"] = lease.Job.Id, ["LeaseToken"] = lease.Token, ["Status"] = PostCallStatus.Running };
        var result = await _data.UpdateWhereAsync(Connection, Table, set, where, Tag(lease.Job.CallSid), ct);
        if (!result.Ok)
        {
            _logger.LogError("POSTCALL [{Tag}] the {Stage} job could not be recorded as {What}: {Error}", CallTrace.Tag(lease.Job.CallSid), lease.Job.Stage, what, result.Error);
            return PostCallWrite.Error;
        }
        if (result.Rows == 0)
        {
            lease.Lost = true;
            _logger.LogWarning("POSTCALL [{Tag}] the {Stage} job is no longer held by {Worker} (another worker has it): its change \"{What}\" is dropped",
                CallTrace.Tag(lease.Job.CallSid), lease.Job.Stage, lease.Worker, what);
            return PostCallWrite.Lost;
        }
        return PostCallWrite.Applied;
    }

    private static string Tag(string callSid) => CallTrace.Tag(callSid);

    // A moment as the query takes it: UTC, to the millisecond (datetime2 reads it the same whatever the server's language)
    private static string Text(DateTimeOffset moment) => moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string? Clip(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];

    private static PostCallJob? ToJob(IReadOnlyDictionary<string, string?> row)
    {
        string? Field(string name) => row.TryGetValue(name, out var value) ? value : null;
        DateTimeOffset? At(string name) => DateTimeOffset.TryParse(Field(name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment) ? moment : null;
        int Int(string name) => int.TryParse(Field(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

        if (!long.TryParse(Field("PostCallJobId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || Field("CallSid") is not { } sid || Field("Stage") is not { } stage)
            return null;
        return new PostCallJob(id, sid, stage, Field("Environment") ?? "", Field("Status") ?? "", Int("Attempts"), Int("Revision"), At("NextAttemptAt") ?? DateTimeOffset.MinValue,
            Field("LockedBy"), At("LockedUntil"), Field("LeaseToken"), Field("WaitingFor"), At("WaitUntil"), Field("LastError"), Field("Result"),
            At("CreatedAt") ?? DateTimeOffset.MinValue, At("UpdatedAt") ?? DateTimeOffset.MinValue, At("CompletedAt"));
    }
}
