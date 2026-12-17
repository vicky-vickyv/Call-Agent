using IVRAgent.Infrastructure.Analysis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using IVRAgent.Voice.Calls;

namespace IVRAgent.Api.Controllers;

// The part of a call passed to a person, in words: what the person said and what the caller said to them, from the second transcript of the whole-call recording. For the Conversation tab
// of the call drawer. A signed-in operator only: these are words of a real conversation.
[ApiController]
[Route("api/calls")]
[Authorize]
public sealed class TeamPartController : ControllerBase
{
    private readonly CallStore _calls;
    private readonly AnalysisReader _reader;
    private readonly ILogger<TeamPartController> _logger;

    public TeamPartController(CallStore calls, AnalysisReader reader, ILogger<TeamPartController> logger)
    {
        _calls = calls;
        _reader = reader;
        _logger = logger;
    }

    // GET /api/calls/{callSid}/team-part: { available, reason, lines: [{ who: "person" | "caller", startMs, endMs, text }] } with the times on the call's timeline (as the transcript's)
    [HttpGet("{callSid}/team-part")]
    public async Task<IActionResult> Get(string callSid, CancellationToken ct)
    {
        var record = _calls.Snapshot(callSid);
        if (record is null)
            return NotFound(new { error = $"no call with CallSid '{callSid}'" });
        if (record.WholeRecording is not { Status: WholeCallRecording.Downloaded, OffsetMs: { } offset } whole || !whole.Segments.Any(s => s.Who != CallSegment.Assistant))
            return Ok(new { available = false, reason = "The call was not passed to a person, or the recording of the whole call is not kept.", lines = Array.Empty<object>() });
        if (!_reader.Enabled)
            return Ok(new { available = false, reason = "The call reviews are not set up, so the person's part was not written down.", lines = Array.Empty<object>() });

        var (json, error) = await _reader.GetSecondTranscriptAsync(callSid, ct);
        if (error is not null)
        {
            _logger.LogWarning("CALLS [{Tag}] the second transcript could not be read: {Error}", record.Tag, error);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "The transcript could not be read." });
        }
        if (json is null)
            return Ok(new { available = false, reason = "The person's part has not been written down yet.", lines = Array.Empty<object>() });

        var lines = WholeCallTimeline.TeamPart(DeepgramSecondTranscriber.FromJson(json), whole.Segments, offset);
        _logger.LogInformation("CALLS [{Tag}] the person's part accessed: {Count} line(s)", record.Tag, lines.Count);
        return Ok(new { available = true, reason = (string?)null, lines });
    }
}
