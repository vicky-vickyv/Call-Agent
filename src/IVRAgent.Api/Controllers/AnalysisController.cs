using IVRAgent.Api.Auth;
using IVRAgent.Application.Auth;
using IVRAgent.Infrastructure.Analysis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using IVRAgent.Voice.Calls;

namespace IVRAgent.Api.Controllers;

// The after-call reviews: a list with the flat columns (to filter, sort and count), one call's whole review, and "analyse this call" for a call that has already ended (it starts the same
// after-call chain a call's end does and reports how far it has got). A signed-in operator only, like the dashboard. Nothing here touches a live call.
[ApiController]
[Route("api/analysis")]
[Authorize]
[RequiresAnyPermission(
    Permissions.PageOverview, Permissions.PageCalls, Permissions.PageLeads,
    Permissions.PageAnalytics, Permissions.PageInsights, Permissions.PagePerformance)]
public sealed class AnalysisController : ControllerBase
{
    private readonly AnalysisReader _reader;
    private readonly PostCallRunner _runner;
    private readonly ILogger<AnalysisController> _logger;

    public AnalysisController(AnalysisReader reader, PostCallRunner runner, ILogger<AnalysisController> logger)
    {
        _reader = reader;
        _runner = runner;
        _logger = logger;
    }

    // GET api/analysis?from=&to=&outcome=&intent=&status=&band=&needsHuman=&minIssues=&limit=
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? outcome, [FromQuery] string? intent,
        [FromQuery] string? status, [FromQuery] string? band, [FromQuery] bool? needsHuman, [FromQuery] int? minIssues, [FromQuery] int limit = 50, CancellationToken ct = default)
    {
        if (!_reader.Enabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The call reviews are not set up." });
        if (from > to)
            return BadRequest(new { error = "The start date must be before the end date." });
        var (ok, error, rows) = await _reader.ListAsync(new AnalysisFilter(from, to, outcome, intent, status, band, needsHuman, minIssues, limit), ct);
        if (!ok)
        {
            _logger.LogWarning("ANALYSIS the list could not be read: {Error}", error);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "The reviews could not be read." });
        }
        return Ok(new { count = rows.Count, limit = Math.Clamp(limit, 1, AnalysisReader.MaxLimit), calls = rows });
    }

    // GET api/analysis/{callSid}
    [HttpGet("{callSid}")]
    public async Task<IActionResult> One(string callSid, CancellationToken ct)
    {
        if (!_reader.Enabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The call reviews are not set up." });
        var (detail, error) = await _reader.GetAsync(callSid, ct);
        if (error is not null)
        {
            _logger.LogWarning("ANALYSIS the review could not be read: {Error}", error);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "The review could not be read." });
        }
        if (detail is null)
            return NotFound(new { error = "There is no review of this call (yet)." });
        return Ok(new { call = detail.Call, review = detail.Review, measured = detail.Measured, checks = detail.Checks, issues = detail.Issues, secondTranscript = detail.HasSecondTranscript, promptVersion = detail.PromptVersion, conversation = detail.Conversation });
    }

    // POST api/analysis/{callSid}/run: analyse a call that has ended (its second transcript from the recording and its review from the call's data). Asking again while it runs, or
    // after it has finished, does nothing more. A call that failed is started again.
    [HttpPost("{callSid}/run")]
    public async Task<IActionResult> Run(string callSid, CancellationToken ct)
    {
        if (!_runner.Enabled || !_reader.Enabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The call reviews are not set up." });
        var started = await _runner.StartAsync(callSid, ct);
        _logger.LogInformation("ANALYSIS run requested for {CallSid}: {Result}", callSid, started);
        return started switch
        {
            StartResult.NoCall => NotFound(new { error = "That call is not in the call history yet (it is saved when the call ends)." }),
            StartResult.NotSetUp => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The call reviews are not set up." }),
            StartResult.AlreadyDone => Ok(new { started = false, state = "done" }),
            _ => Accepted(new { started = started == StartResult.Started, state = "running" }),
        };
    }

    // GET api/analysis/{callSid}/status: idle | running | failed | skipped | done, with each stage's state
    [HttpGet("{callSid}/status")]
    public async Task<IActionResult> Status(string callSid, CancellationToken ct)
    {
        if (!_runner.Enabled || !_reader.Enabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The call reviews are not set up." });
        var reviewed = await _reader.HasReviewAsync(callSid, ct);
        if (reviewed is null)
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "The review could not be read." });
        var status = await _runner.StatusAsync(callSid, reviewed.Value, ct);
        return Ok(new { state = status.State, error = status.Error, reason = status.Reason, stages = status.Stages });
    }
}
