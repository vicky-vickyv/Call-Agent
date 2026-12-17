using IVRAgent.Api.Auth;
using IVRAgent.Application.Auth;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Services;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Calls;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVRAgent.Api.Controllers;

// Thin HTTP edge: dashboard work lives in IDashboardService.
[ApiController]
[Route("api/dashboard")]
[Authorize]
public sealed class DashboardController : ControllerBase
{
    private readonly IDashboardService _dashboard;
    private readonly IDashboardHistoryReader _history;
    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;
    private readonly ISubmissionStore _submissions;
    private readonly ILogger<DashboardController> _logger;

    public DashboardController(
        IDashboardService dashboard,
        IDashboardHistoryReader history,
        CallStore calls,
        RecordingStore recordings,
        ISubmissionStore submissions,
        ILogger<DashboardController> logger)
    {
        _dashboard = dashboard;
        _history = history;
        _calls = calls;
        _recordings = recordings;
        _submissions = submissions;
        _logger = logger;
    }

    [HttpGet]
    [RequiresAnyPermission(
        Permissions.PageOverview, Permissions.PageCalls, Permissions.PageAppointments, Permissions.PageLeads,
        Permissions.PageAnalytics, Permissions.PageInsights, Permissions.PagePerformance, Permissions.PageJobs,
        Permissions.PageKnowledge, Permissions.PageAdmin)]
    public IActionResult Index() => Redirect("/dashboard");

    [HttpGet("data")]
    [RequiresAnyPermission(
        Permissions.PageOverview, Permissions.PageCalls, Permissions.PageAppointments, Permissions.PageLeads,
        Permissions.PageAnalytics, Permissions.PageInsights, Permissions.PagePerformance, Permissions.PageJobs,
        Permissions.PageKnowledge, Permissions.PageAdmin)]
    public async Task<IActionResult> Data([FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null, CancellationToken ct = default)
    {
        var result = await _dashboard.GetDashboardDataAsync(from, to, ct);
        if (!result.Ok)
            return BadRequest(new { error = result.Error });
        return Ok(result.Payload);
    }

    // DELETE /api/dashboard/calls/{callSid}: the history row (and the rows that belong to it), the saved request,
    // the lead mark, the call record, the recording, and the request files. Appointments are left as they are.
    // A call still in progress is left alone. A database failure rolls back. A file that cannot be deleted is reported.
    [HttpDelete("calls/{callSid}")]
    [RequiresAnyPermission(Permissions.PageCalls)]
    public async Task<IActionResult> DeleteCall(string callSid, CancellationToken ct)
    {
        var sid = callSid.Trim();
        if (sid.Length is 0 or > 64 || !sid.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            return BadRequest(new { error = "That call id is not valid." });
        if (_calls.IsInProgress(sid) || _recordings.IsRecording(sid))
            return Conflict(new { error = "This call is still in progress." });

        StoredCallDelete stored;
        try
        {
            stored = await _calls.WithHistoryAsync(async () =>
            {
                if (!_calls.MarkDeleted(sid))
                    return StoredCallDelete.Failed("The call could not be deleted.");
                try
                {
                    var result = await _history.DeleteStoredAsync(sid, ct);
                    if (!result.Committed)
                        _calls.UnmarkDeleted(sid);
                    return result;
                }
                catch
                {
                    _calls.UnmarkDeleted(sid);
                    throw;
                }
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _calls.UnmarkDeleted(sid);
            _logger.LogError(ex, "DASHBOARD delete failed for CallSid={CallSid}", sid);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The call could not be deleted." });
        }
        if (!stored.Committed)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = stored.Error ?? "The call could not be deleted." });

        var saved = _calls.DeleteSaved(sid);
        var recordings = _recordings.Delete(sid);
        var submissions = _submissions.DeleteForCall(sid);
        var fileError = saved.Error ?? recordings.Error ?? submissions.Error;
        if (fileError is not null)
        {
            _logger.LogError("DASHBOARD delete left a file for CallSid={CallSid}: {Error}", sid, fileError);
            var message = stored.Removed
                ? "The call was removed from the database, but a saved file could not be deleted."
                : "A saved file for this call could not be deleted.";
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = message });
        }
        if (!stored.Removed && !saved.Removed && recordings.Deleted == 0 && submissions.Deleted == 0)
        {
            if (!_calls.UnmarkDeleted(sid))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The call could not be deleted." });
            return NotFound(new { error = "That call is not in the call history." });
        }

        _logger.LogInformation("DASHBOARD call deleted CallSid={CallSid} stored={Stored} record={Record} recordings={Recordings} submissions={Submissions}",
            sid, stored.Removed, saved.Removed, recordings.Deleted, submissions.Deleted);
        return Ok(new { deleted = true });
    }

    [HttpGet("calls/{callSid}")]
    [RequiresAnyPermission(Permissions.PageOverview, Permissions.PageCalls)]
    public async Task<IActionResult> Call(string callSid)
    {
        var result = await _dashboard.GetCallDetailAsync(callSid, HttpContext.RequestAborted);
        if (!result.Found)
            return NotFound(new { error = "Call details are outside the available retention window." });
        _logger.LogInformation("DASHBOARD call detail accessed for CallSid={CallSid}", callSid);
        return Ok(result.Payload);
    }

    [HttpGet("health")]
    [RequiresPermission(Permissions.SetupManage)]
    public async Task<IActionResult> Health(CancellationToken ct) =>
        Ok(await _dashboard.GetHealthPayloadAsync(ct));

    // GET /api/dashboard/jobs?from=&to=
    [HttpGet("jobs")]
    [RequiresPermission(Permissions.PageJobs)]
    public async Task<IActionResult> Jobs([FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null, CancellationToken ct = default)
    {
        var result = await _dashboard.GetJobsAsync(from, to, ct);
        if (!result.Ok)
            return BadRequest(new { error = result.Error });
        return Ok(result.Payload);
    }

    // GET /api/dashboard/users
    [HttpGet("users")]
    [RequiresPermission(Permissions.PageAdmin)]
    public async Task<IActionResult> Users(CancellationToken ct)
    {
        var result = await _dashboard.GetUsersAsync(ct);
        return Ok(result.Payload);
    }

    // GET /api/dashboard/leads -> { available, reason, leads: [{ callSid, status, handledBy, note, updatedAt }] }
    // A call with no row is New on the board. The table is a setting (Agent:Leads:Table); none: available is false.
    [HttpGet("leads")]
    [RequiresPermission(Permissions.PageLeads)]
    public async Task<IActionResult> Leads(CancellationToken ct) =>
        Ok(await _dashboard.GetLeadsAsync(ct));

    // GET /api/dashboard/lead-board?from=&to= -> one customer per full phone number, with every qualifying request.
    // A customer is included when any qualifying call falls in the range. Older requests for that customer are included too.
    [HttpGet("lead-board")]
    [RequiresPermission(Permissions.PageLeads)]
    public async Task<IActionResult> LeadBoard([FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null, CancellationToken ct = default) =>
        Ok(await _dashboard.GetLeadBoardAsync(from, to, ct));

    // POST /api/dashboard/leads/{callSid} { status } -> the saved row. status is new, contacted, or done.
    [HttpPost("leads/{callSid}")]
    [RequiresPermission(Permissions.PageLeads)]
    public async Task<IActionResult> SaveLead(string callSid, [FromBody] LeadStatusBody? body, CancellationToken ct)
    {
        var who = User.FindFirst("display_name")?.Value ?? User.Identity?.Name ?? "Operator";
        var saved = await _dashboard.SaveLeadAsync(callSid, body?.Status, who, ct);
        if (saved.Invalid)
            return BadRequest(new { error = "The status must be new, contacted, or done." });
        if (saved.Row is not { } row)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = saved.Error ?? "The lead could not be saved." });
        return Ok(new { callSid = row.CallSid, status = row.Status, handledBy = row.HandledBy, note = row.Note, updatedAt = row.UpdatedAt });
    }

    // GET /api/dashboard/meetings?from=&to=
    [HttpGet("meetings")]
    [RequiresPermission(Permissions.PageAppointments)]
    public async Task<IActionResult> Meetings([FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null, CancellationToken ct = default)
    {
        var result = await _dashboard.GetMeetingsAsync(from, to, ct);
        if (!result.Ok)
            return BadRequest(new { error = result.Error });
        return Ok(result.Payload);
    }
}

public sealed class LeadStatusBody
{
    public string? Status { get; set; }
}
