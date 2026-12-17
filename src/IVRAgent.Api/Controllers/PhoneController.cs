using IVRAgent.Api.Auth;
using IVRAgent.Application.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using IVRAgent.Infrastructure.External.Twilio;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Phone;

namespace IVRAgent.Api.Controllers;

public sealed record PhoneTokenResponse(string Token, string Identity, DateTimeOffset ExpiresAt, string Calls);
public sealed record PhoneEvent(string? Identity, string? Event, string? Detail);

// What the dev phone can choose before a call: who it calls as, and the route (the desk is chosen IN the call, by the front desk's keypad menu)
public sealed record PhoneCaller(string Id, string Label, string? Number);
public sealed record PhoneRoute(string Id, string Label);
public sealed record PhoneOptions(IReadOnlyList<PhoneCaller> Callers, string? DefaultCaller,
    IReadOnlyList<PhoneRoute> Routes, string DefaultRoute);

// The web phone (wwwroot/phone.html): hands the page a short-lived Twilio access token, and writes what
// happens in the browser (microphone, connect, errors) to the daily log as WEBPHONE lines, since those
// failures never reach the server otherwise. Only for a signed-in operator: a token lets its holder place Twilio calls.
[ApiController]
[Route("api/phone")]
[Authorize]
[RequiresPermission(Permissions.PageWebPhone)]
public sealed class PhoneController : ControllerBase
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1);

    private readonly TwilioOptions _twilio;
    private readonly ILogger<PhoneController> _logger;

    public PhoneController(IOptions<TwilioOptions> twilio, ILogger<PhoneController> logger)
    {
        _twilio = twilio.Value;
        _logger = logger;
    }

    // POST /api/phone/token -> { token, identity, expiresAt, calls }
    [HttpPost("token")]
    public ActionResult<PhoneTokenResponse> Token()
    {
        var missing = _twilio.WebPhoneMissing();
        if (missing.Count > 0)
        {
            _logger.LogWarning("WEBPHONE no token: {Missing} not set (appsettings.Development.json)", string.Join(", ", missing));
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = $"Web phone not set up: add {string.Join(", ", missing)} to appsettings.Development.json, then restart.",
            });
        }

        var identity = $"webphone-{Guid.NewGuid().ToString("N")[..6]}";
        var now = DateTimeOffset.UtcNow;
        var token = TwilioAccessToken.Create(_twilio.AccountSid!.Trim(), _twilio.ApiKeySid!.Trim(), _twilio.ApiKeySecret!.Trim(),
            identity, _twilio.TwimlAppSid!.Trim(), TokenLifetime, now);
        var calls = _twilio.WebPhoneDialsNumber && !string.IsNullOrWhiteSpace(_twilio.PhoneNumber)
            ? _twilio.PhoneNumber.Trim()
            : "the agent directly";

        _logger.LogInformation("WEBPHONE [{Identity}] token issued for {Minutes} min; calls go to {Calls}",
            identity, (int)TokenLifetime.TotalMinutes, calls);
        return Ok(new PhoneTokenResponse(token, identity, now + TokenLifetime, calls));
    }

    // GET /api/phone/options -> { callers, defaultCaller, routes, defaultRoute }: what the dev phone offers before a call.
    //   callers: Twilio:WebPhoneCallers (empty outside Development); defaultCaller: the one whose number is Twilio:WebPhoneCallerNumber
    //   routes: through our number (when it is set) / straight to the agent
    [HttpGet("options")]
    public ActionResult<PhoneOptions> Options()
    {
        var callers = _twilio.WebPhoneCallers
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .Select(c => new PhoneCaller(c.Id.Trim(), string.IsNullOrWhiteSpace(c.Label) ? c.Id.Trim() : c.Label.Trim(),
                string.IsNullOrWhiteSpace(c.Number) ? null : c.Number.Trim()))
            .ToList();
        var defaultNumber = Digits(_twilio.WebPhoneCallerNumber);
        var defaultCaller = callers.FirstOrDefault(c => defaultNumber.Length > 0 && Digits(c.Number) == defaultNumber)?.Id;

        var number = _twilio.PhoneNumber?.Trim();
        var routes = new List<PhoneRoute>();
        if (!string.IsNullOrEmpty(number))
            routes.Add(new(IVRAgent.Voice.Phone.WebPhoneRoutes.Number, $"Through our phone number ({number})"));
        routes.Add(new(IVRAgent.Voice.Phone.WebPhoneRoutes.Agent, "Straight to the agent"));
        var defaultRoute = _twilio.WebPhoneDialsNumber && !string.IsNullOrEmpty(number) ? IVRAgent.Voice.Phone.WebPhoneRoutes.Number : IVRAgent.Voice.Phone.WebPhoneRoutes.Agent;

        _logger.LogInformation("WEBPHONE options: {Callers} caller(s), default route {Route}", callers.Count, defaultRoute);
        return Ok(new PhoneOptions(callers, defaultCaller, routes, defaultRoute));
    }

    private static string Digits(string? number) => new((number ?? "").Where(char.IsAsciiDigit).ToArray());

    // POST /api/phone/event { identity, event, detail } -> logged as one WEBPHONE line
    [HttpPost("event")]
    public IActionResult Event([FromBody] PhoneEvent body)
    {
        var name = Clip(body.Event, 40);
        if (name.Length == 0)
            return BadRequest(new { error = "event is required" });

        var isProblem = name.Contains("error", StringComparison.OrdinalIgnoreCase)
                     || name.Contains("fail", StringComparison.OrdinalIgnoreCase)
                     || name.Contains("denied", StringComparison.OrdinalIgnoreCase);
        _logger.Log(isProblem ? LogLevel.Warning : LogLevel.Information, "WEBPHONE [{Identity}] browser: {Event}{Detail}",
            Clip(body.Identity, 40) is { Length: > 0 } id ? id : "-", name, Clip(body.Detail, 300) is { Length: > 0 } d ? $": {d}" : "");
        return NoContent();
    }

    private static string Clip(string? text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }
}
