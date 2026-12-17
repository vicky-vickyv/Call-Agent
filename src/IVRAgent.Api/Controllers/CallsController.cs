using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using IVRAgent.Api.Auth;
using IVRAgent.Application.Auth;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Calls;

namespace IVRAgent.Api.Controllers;

// What happened on each call: a list, and the whole record of one. Only for a signed-in operator:
// a record holds what callers said and the details they gave.
[ApiController]
[Route("api/calls")]
[Authorize]
[RequiresAnyPermission(Permissions.PageOverview, Permissions.PageCalls)]
public sealed class CallsController : ControllerBase
{
    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;
    private readonly ILogger<CallsController> _logger;

    public CallsController(CallStore calls, RecordingStore recordings, ILogger<CallsController> logger)
    {
        _calls = calls;
        _recordings = recordings;
        _logger = logger;
    }

    // GET /api/calls?limit=20: newest first, one short line per call: how far it got, how it ended, whether a request was taken
    [HttpGet]
    public IActionResult List([FromQuery] int limit = 20)
    {
        var calls = _calls.List(Math.Clamp(limit, 1, 200));
        return Ok(new { folder = _calls.Folder, count = calls.Count, calls });
    }

    // GET /api/calls/{callSid}: the checkpoints (C6 to C20, each passed / failed / waiting with its time), the transcript,
    // the tools GPT used, sentences the guard replaced, timings, counters and the collected data
    [HttpGet("{callSid}")]
    public IActionResult Get(string callSid) =>
        GetRecord(callSid);

    private IActionResult GetRecord(string callSid)
    {
        var json = _calls.ToJson(callSid);
        if (json is null) return NotFound(new { error = $"no call with CallSid '{callSid}' (GET /api/calls lists them)" });
        _logger.LogInformation("CALLS detail record accessed CallSid={CallSid}", callSid);
        return Content(WithNumbersMasked(json), "application/json");
    }

    // The record keeps the caller's and the called number as they came; what is shown has them masked ("from" and "to"). A record that cannot be read as JSON is sent as it is.
    public static string WithNumbersMasked(string json)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject record)
                return json;
            foreach (var name in new[] { "from", "to" })
                if (record[name] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var number))
                    record[name] = PhoneMask.Shown(number);
            return record.ToJsonString(CallStore.Json);
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }
    }

    // GET /api/calls/{callSid}/recording: the call as a stereo WAV (caller left; right: the agent, or the person the call was passed to). It is Twilio's recording of the whole call when
    // that is kept and was placed on the call's timeline (the part with a person is in it), else our own recording of the audio stream (the agent and the caller only).
    // ?part=agent always gives our own. Opens in the browser's player (seeking works: range requests are answered); save it from there.
    [HttpGet("{callSid}/recording")]
    public IActionResult Recording(string callSid, [FromQuery] string? part = null)
    {
        if (!string.IsNullOrWhiteSpace(part) && !string.Equals(part, "agent", StringComparison.OrdinalIgnoreCase) && !string.Equals(part, "full", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "part can be left out, or be full (the whole call when it was kept) or agent (our own recording of the audio stream)" });
        var own = string.Equals(part, "agent", StringComparison.OrdinalIgnoreCase);
        var path = own ? _recordings.FindFile(callSid) : _recordings.Playback(_calls.Snapshot(callSid), callSid).Path;
        if (path is not null)
        {
            _logger.LogInformation("CALLS recording accessed CallSid={CallSid}{Part}", callSid, own ? " (our own recording)" : "");
            Response.Headers.CacheControl = "private, no-store";   // a recording of people: never kept in the browser's cache or a shared one (the player streams it)
            return PhysicalFile(path, "audio/wav", enableRangeProcessing: true);
        }
        if (_recordings.IsRecording(callSid))
            return Conflict(new { error = "this call is still being recorded: try again when it has ended" });
        return NotFound(new
        {
            error = $"no recording for '{callSid}': it was never made (GET /api/calls/{callSid} says why under checkpoint C19), or it is older than "
                  + $"{(_recordings.RetentionDays > 0 ? $"{_recordings.RetentionDays} days" : "the retention")} and was deleted",
        });
    }
}
