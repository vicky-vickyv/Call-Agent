using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Auth;
using IVRAgent.Application.Dashboard;

namespace IVRAgent.Application.Services;

public interface IDashboardService
{
    Task<DashboardHistory> GetHistoryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
    Task<bool> PingHistoryAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<string, string?>?> FindCallAsync(string callSid, CancellationToken ct);
    Task<DashboardHealthSnapshot> GetHealthAsync(CancellationToken ct);
    Task<DashboardDataResult> GetDashboardDataAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);
    Task<DashboardCallDetailResult> GetCallDetailAsync(string callSid, CancellationToken ct);
    Task<object> GetHealthPayloadAsync(CancellationToken ct);
    Task<DashboardDataResult> GetMeetingsAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);
    Task<DashboardDataResult> GetJobsAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);
    Task<DashboardDataResult> GetUsersAsync(CancellationToken ct);
    Task<object> GetLeadsAsync(CancellationToken ct);
    Task<object> GetLeadBoardAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);
    Task<LeadSaveResult> SaveLeadAsync(string? callSid, string? status, string handledBy, CancellationToken ct);
}

public sealed class DashboardService : IDashboardService
{
    private readonly IDashboardHistoryReader _history;
    private readonly IDashboardHealthMonitor _health;
    private readonly ICallReadStore _calls;
    private readonly IRecordingReadStore _recordings;
    private readonly IFlowReadStore _flows;
    private readonly IHostEnvironmentInfo _host;
    private readonly IDashboardMeetingsReader _meetings;
    private readonly IDashboardJobsReader _jobs;
    private readonly IAppUserStore _users;
    private readonly IDashboardLeadsStore _leads;

    public DashboardService(
        IDashboardHistoryReader history,
        IDashboardHealthMonitor health,
        ICallReadStore calls,
        IRecordingReadStore recordings,
        IFlowReadStore flows,
        IHostEnvironmentInfo host,
        IDashboardMeetingsReader meetings,
        IDashboardJobsReader jobs,
        IAppUserStore users,
        IDashboardLeadsStore leads)
    {
        _history = history;
        _health = health;
        _calls = calls;
        _recordings = recordings;
        _flows = flows;
        _host = host;
        _meetings = meetings;
        _jobs = jobs;
        _users = users;
        _leads = leads;
    }

    public Task<DashboardHistory> GetHistoryAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        _history.ReadAsync(from, to, ct);

    public Task<bool> PingHistoryAsync(CancellationToken ct) => _history.PingAsync(ct);

    public Task<IReadOnlyDictionary<string, string?>?> FindCallAsync(string callSid, CancellationToken ct) =>
        _history.FindCallAsync(callSid, ct);

    public Task<DashboardHealthSnapshot> GetHealthAsync(CancellationToken ct) => _health.GetAsync(ct);

    public async Task<DashboardDataResult> GetDashboardDataAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var all = _calls.List(200)
            .GroupBy(x => x.CallSid, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(x => x.StartedAt).First())
            .OrderByDescending(x => x.StartedAt)
            .ToList();
        var end = to ?? DateTimeOffset.Now;
        var start = from ?? end.AddDays(-6);
        if (start > end)
            return DashboardDataResult.BadRequest("The start date must be before the end date.");

        var selected = all.Where(c => c.StartedAt >= start && c.StartedAt <= end).ToList();
        var active = all.Where(IsActive).ToList();
        var stored = await _history.ReadAsync(start, end, ct);
        var durations = selected.Select(c => CallLength.Seconds(c.DurationSeconds, c.TwilioDurationSeconds)).Where(x => x.HasValue).Select(x => x!.Value).ToList();

        var dayGroups = stored.Available
            ? stored.Daily.Select(x => new { date = ParseDate(x, "Day"), total = Number(x, "Total"), inbound = Number(x, "Incoming"), completed = Number(x, "Completed") }).ToList()
            : selected.GroupBy(c => c.StartedAt.Date).OrderBy(g => g.Key).Select(g => new { date = g.Key, total = g.Count(), inbound = g.Count(IsInbound), completed = g.Count(IsCompleted) }).ToList();
        var hourGroups = stored.Available
            ? stored.Hourly.Select(x => new { hour = Number(x, "Hour"), total = Number(x, "Total") }).ToList()
            : selected.GroupBy(c => c.StartedAt.Hour).OrderBy(g => g.Key).Select(g => new { hour = g.Key, total = g.Count() }).ToList();

        var completed = stored.Available ? Number(stored.Totals, "Completed") : selected.Count(IsCompleted);
        var failed = stored.Available ? Number(stored.Totals, "Failed") : selected.Count(c => IsFailed(Status(c)));
        var aiCalls = stored.Available ? Number(stored.Totals, "AiHandled") : selected.Count(c => c.Replies > 0);
        var total = stored.Available ? Number(stored.Totals, "Total") : selected.Count;
        var incoming = stored.Available ? Number(stored.Totals, "Incoming") : selected.Count(IsInbound);
        var outgoing = stored.Available ? Number(stored.Totals, "Outgoing") : selected.Count(IsOutbound);
        var avgDuration = stored.Available ? NullableNumber(stored.Totals, "AvgDuration") : durations.Count == 0 ? null : durations.Average();
        var totalSeconds = stored.Available ? NullableNumber(stored.Totals, "TotalSeconds") : durations.Count == 0 ? null : durations.Sum();

        List<DashboardCallRowDto> history = stored.Available
            ? stored.Calls.Select(ToCallRow).ToList()
            : selected.Take(100).Select(ToCallRow).ToList();

        var payload = new
        {
            generatedAt = DateTimeOffset.Now,
            range = new { from = start, to = end },
            coverage = new
            {
                retainedCalls = stored.Available ? total : all.Count,
                maxInMemory = stored.Available ? (int?)null : 200,
                source = stored.Available ? "the call history table and active CallStore" : "CallStore fallback",
                persistentHistory = stored.Available
            },
            kpis = new
            {
                total = total + (stored.Available ? active.Count : 0),
                incoming = incoming + (stored.Available ? active.Count(IsInbound) : 0),
                outgoing = outgoing + (stored.Available ? active.Count(IsOutbound) : 0),
                completed,
                missed = stored.Available ? Number(stored.Totals, "Missed") : selected.Count(c => Status(c) is "no-answer" or "busy"),
                failed,
                active = active.Count,
                aiHandled = aiCalls,
                humanAssisted = (int?)null,
                avgDurationSeconds = avgDuration,
                totalMinutes = totalSeconds is null ? null : totalSeconds / 60,
                resolutionRate = (double?)null
            },
            charts = new
            {
                daily = dayGroups,
                hourly = Enumerable.Range(0, 24).Select(h => new { hour = h, total = hourGroups.FirstOrDefault(x => x.hour == h)?.total ?? 0 }),
                direction = new { incoming = incoming + (stored.Available ? active.Count(IsInbound) : 0), outgoing = outgoing + (stored.Available ? active.Count(IsOutbound) : 0) },
                outcomes = new { completed, missed = stored.Available ? Number(stored.Totals, "Missed") : selected.Count(c => Status(c) is "no-answer" or "busy"), failed },
                ai = new { handled = aiCalls, humanAssisted = (int?)null },
                successPercent = total == 0 ? (double?)null : completed * 100d / total
            },
            insights = new
            {
                resolved = (int?)null,
                unresolved = (int?)null,
                humanAssistance = (int?)null,
                quoteInquiries = (int?)null,
                paymentInquiries = (int?)null,
                existingCustomers = stored.Available ? Number(stored.Totals, "ExistingCustomers") : selected.Count(c => c.CallerKnown == true),
                newCustomers = (int?)null,
                followUps = (int?)null,
                requestsCaptured = stored.Available ? Number(stored.Totals, "RequestsCaptured") : selected.Count(c => c.RequestSubmitted)
            },
            calls = history.Concat(stored.Available ? active.Select(ToCallRow) : Enumerable.Empty<DashboardCallRowDto>()).DistinctBy(x => x.callSid).Take(500),
            live = active.Select(c => new
            {
                callSid = c.CallSid,
                caller = PhoneMask.Shown(c.From),
                direction = c.Direction,
                status = Status(c),
                startedAt = c.StartedAt,
                durationSeconds = (double?)Math.Max(0, (DateTimeOffset.Now - c.StartedAt).TotalSeconds),
                flow = c.Flow,
                persona = c.Persona,
                known = c.CallerKnown,
                stage = c.LastPassedCheckpoint
            }).ToList()
        };

        return new DashboardDataResult { Payload = payload };
    }

    public async Task<DashboardCallDetailResult> GetCallDetailAsync(string callSid, CancellationToken ct)
    {
        var live = _calls.Snapshot(callSid);
        if (live is not null)
        {
            return new DashboardCallDetailResult
            {
                Found = true,
                Payload = new
                {
                    callSid = live.CallSid,
                    tag = live.Tag,
                    caller = PhoneMask.Shown(live.From),
                    called = PhoneMask.Shown(live.To),
                    direction = live.Direction,
                    flow = live.Flow,
                    persona = live.Persona,
                    organization = live.Organization,
                    startedAt = live.StartedAt,
                    endedAt = live.EndedAt,
                    durationSeconds = CallLength.Seconds(live.DurationSeconds, live.TwilioDurationSeconds),
                    status = Status(live),
                    outcome = live.EndReason,
                    known = live.CallerKnown,
                    callerName = live.CallerName,
                    verified = live.Verified,
                    transcript = live.Transcript,
                    checkpoints = live.Checkpoints,
                    problems = live.Problems,
                    tools = live.Tools,
                    recording = live.HasRecording,
                    recordingUrl = live.HasRecording ? $"/api/calls/{Uri.EscapeDataString(live.CallSid)}/recording" : null,
                    recordingKind = live.RecordingKind,                  // whole: Twilio's recording of the whole call (with the part passed to a person); own: the agent and the caller only
                    recordingOffsetMs = live.RecordingOffsetMs,          // a moment of the call at T ms is at T + this in a whole recording
                    recordingSeconds = live.RecordingSeconds,
                    segments = live.Segments,                            // who is heard when in a whole recording: assistant, ringing, person (ms of the file)
                    wholeRecordingStatus = live.WholeStatus,             // how Twilio's recording got on (null: not asked for)
                    transfer = live.Transfer,
                    summary = (string?)null,
                    intent = (string?)null,
                    followUp = (string?)null
                }
            };
        }

        var stored = await _history.FindCallAsync(callSid, ct);
        if (stored is null)
            return new DashboardCallDetailResult { Found = false };

        return new DashboardCallDetailResult
        {
            Found = true,
            Payload = new
            {
                callSid = Get(stored, "CallSid"),
                tag = (string?)null,
                caller = PhoneMask.Shown(Get(stored, "CallerNumber")),
                called = PhoneMask.Shown(Get(stored, "CalledNumber")),
                direction = Get(stored, "Direction"),
                flow = Get(stored, "Flow"),
                persona = Get(stored, "Persona"),
                organization = (string?)null,
                startedAt = Get(stored, "StartedAt"),
                endedAt = Get(stored, "EndedAt"),
                durationSeconds = Get(stored, "DurationSeconds"),
                status = Get(stored, "Status"),
                outcome = Get(stored, "EndReason"),
                transcript = Array.Empty<object>(),
                checkpoints = Array.Empty<object>(),
                problems = Array.Empty<object>(),
                tools = Array.Empty<object>(),
                recording = !string.IsNullOrWhiteSpace(Get(stored, "RecordingFile")),
                recordingUrl = (string?)null,
                summary = (string?)null,
                known = IsYes(Get(stored, "CallerKnown")),
                verified = IsYes(Get(stored, "Verified")),
                intent = (string?)null,
                followUp = (string?)null,
                detailsUnavailable = "Transcript and recording metadata were not retained in this call record."
            }
        };
    }

    public async Task<object> GetHealthPayloadAsync(CancellationToken ct)
    {
        var health = await _health.GetAsync(ct);
        var records = _calls.List(200);
        var mediaActive = records.Any(IsActive);
        return new
        {
            generatedAt = health.GeneratedAt,
            twilio = health.Twilio,
            openAi = health.OpenAi,
            backend = new { status = "online", detail = $"ASP.NET {_host.EnvironmentName}" },
            database = health.Database,
            mediaStream = new
            {
                status = mediaActive ? "active" : health.MediaStreamStatus,
                detail = health.MediaStreamDetail
            },
            lastCallRecord = records.Select(x => x.StartedAt).DefaultIfEmpty().Max(),
            flowsLoaded = _flows.Count,
            webhookErrors = (int?)null
        };
    }

    public async Task<DashboardDataResult> GetMeetingsAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? DateTimeOffset.Now;
        var start = from ?? end.AddDays(-6);
        if (start > end)
            return DashboardDataResult.BadRequest("The start date must be before the end date.");
        var result = await _meetings.ReadAsync(start, end, ct);
        return new DashboardDataResult
        {
            Payload = new { available = result.Available, reason = result.Reason, meetings = result.Meetings }
        };
    }

    public async Task<DashboardDataResult> GetJobsAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? DateTimeOffset.Now;
        var start = from ?? end.AddDays(-6);
        if (start > end)
            return DashboardDataResult.BadRequest("The start date must be before the end date.");
        var result = await _jobs.ReadAsync(start, end, ct);
        return new DashboardDataResult
        {
            Payload = new { available = result.Available, reason = result.Reason, jobs = result.Jobs }
        };
    }

    public async Task<DashboardDataResult> GetUsersAsync(CancellationToken ct)
    {
        var list = await _users.ListAsync(ct);
        return new DashboardDataResult
        {
            Payload = new
            {
                available = list is not null,
                users = (list ?? []).Select(u => new { u.UserName, u.Email, u.DisplayName, u.Active, u.LastLoginUtc })
            }
        };
    }

    public async Task<object> GetLeadsAsync(CancellationToken ct)
    {
        var result = await _leads.ReadAsync(ct);
        return new
        {
            available = result.Available,
            reason = result.Reason,
            leads = result.Leads.Select(row => new { callSid = row.CallSid, status = row.Status, handledBy = row.HandledBy, note = row.Note, updatedAt = row.UpdatedAt })
        };
    }

    // One card per customer for the leads board. The full phone number is used only to group and is not returned.
    public async Task<object> GetLeadBoardAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var end = to ?? DateTimeOffset.UtcNow;
        var start = from ?? end.AddDays(-6);
        var result = await _leads.ReadBoardAsync(start, end, ct);
        return new
        {
            available = result.Available,
            reason = result.Reason,
            customers = result.Customers.Select(row => new
            {
                id = row.Id,
                name = row.Name,
                phone = row.Phone,
                status = row.Status,
                openCallSid = row.OpenCallSid,
                priority = row.Priority,
                reason = row.Reason,
                when = row.When,
                requests = row.Requests.Select(request => new
                {
                    callSid = request.CallSid,
                    reason = request.Reason,
                    when = request.When,
                    priority = request.Priority,
                    status = request.Status
                })
            })
        };
    }

    public Task<LeadSaveResult> SaveLeadAsync(string? callSid, string? status, string handledBy, CancellationToken ct) =>
        _leads.SaveAsync(callSid, status, handledBy, ct);

    private DashboardCallRowDto ToCallRow(LiveCallSummaryDto c) => new()
    {
        callSid = c.CallSid,
        caller = PhoneMask.Shown(c.From),
        direction = c.Direction,
        flow = c.Flow,
        persona = c.Persona,
        startedAt = c.StartedAt.ToString("O", CultureInfo.InvariantCulture),
        endedAt = c.EndedAt?.ToString("O", CultureInfo.InvariantCulture),
        durationSeconds = CallLength.Seconds(c.DurationSeconds, c.TwilioDurationSeconds),
        status = Status(c),
        outcome = c.EndReason,
        recording = c.HasRecording || _recordings.HasRecording(c.CallSid),
        turns = c.Turns,
        aiHandled = c.Replies > 0,
        known = c.CallerKnown,
        verified = c.Verified,
        active = IsActive(c),
        endFlow = c.Flow,
        requestSaved = c.RequestSubmitted
    };

    private static DashboardCallRowDto ToCallRow(IReadOnlyDictionary<string, string?> x) => new()
    {
        callSid = Get(x, "CallSid"),
        caller = PhoneMask.Shown(Get(x, "CallerNumber")),
        direction = Get(x, "Direction"),
        flow = Get(x, "Flow"),
        persona = Get(x, "Persona"),
        startedAt = Get(x, "StartedAt"),
        endedAt = Get(x, "EndedAt"),
        durationSeconds = NullableNumber(x, "DurationSeconds"),
        status = Get(x, "Status"),
        outcome = Get(x, "EndReason"),
        recording = !string.IsNullOrWhiteSpace(Get(x, "RecordingFile")),
        turns = Number(x, "Turns"),
        aiHandled = Number(x, "Replies") > 0,
        known = Get(x, "CallerKnown") is { } known && known.Equals("yes", StringComparison.OrdinalIgnoreCase),
        verified = Get(x, "Verified") is { } verified && verified.Equals("yes", StringComparison.OrdinalIgnoreCase),
        active = Get(x, "Status") == "in-progress",
        endFlow = Get(x, "EndFlow"),
        menuChoice = Get(x, "MenuChoice"),
        requestSaved = IsYes(Get(x, "RequestSaved")) == true,
        requestId = Get(x, "RequestId")
    };

    private static bool IsActive(LiveCallSummaryDto c) => c.EndedAt is null && c.TwilioStatus is not ("completed" or "busy" or "no-answer" or "failed" or "canceled");
    private static bool IsInbound(LiveCallSummaryDto c) => c.Direction?.Contains("inbound", StringComparison.OrdinalIgnoreCase) == true;
    private static bool IsOutbound(LiveCallSummaryDto c) => c.Direction?.Contains("outbound", StringComparison.OrdinalIgnoreCase) == true;
    private static bool IsCompleted(LiveCallSummaryDto c) => Status(c) == "completed";
    private static bool IsFailed(string status) => status is "failed" or "canceled";
    private static string Status(LiveCallSummaryDto c) => CallEndReasons.Status(c.TwilioStatus, c.EndedAt is not null, c.EndReason);
    private static string Status(LiveCallDetailDto c) => CallEndReasons.Status(c.TwilioStatus, c.EndedAt is not null, c.EndReason);

    private static int Number(IReadOnlyDictionary<string, string?>? row, string name) =>
        int.TryParse(Get(row, name), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static double? NullableNumber(IReadOnlyDictionary<string, string?>? row, string name) =>
        double.TryParse(Get(row, name), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static DateTime ParseDate(IReadOnlyDictionary<string, string?> row, string name) =>
        DateTime.TryParse(Get(row, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d) ? d : DateTime.MinValue;
    private static string? Get(IReadOnlyDictionary<string, string?>? row, string name) =>
        row is not null && row.TryGetValue(name, out var v) ? v : null;
    private static bool? IsYes(string? value) =>
        value is null ? null : value.Equals("yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase);
}
