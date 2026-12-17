using IVRAgent.Api.Auth;
using IVRAgent.Application.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using IVRAgent.Application.Diagnostics;
using IVRAgent.Infrastructure.Diagnostics;
using IVRAgent.Infrastructure.External.Twilio;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Api.Controllers;

// What the Twilio console needs: the number's "A call comes in" = VoiceWebhook (HTTP POST) and
// "Call status changes" = StatusCallback (HTTP POST); the web phone's TwiML App Voice URL = TwimlAppVoiceUrl.
public sealed record TwilioSetupReport(
    bool Ok, string? Problem, string? PublicUrl, string? VoiceWebhook, string? StatusCallback,
    string? PhoneNumber, bool AccountSidSet, bool AuthTokenSet, bool SignatureCheck,
    string? TwimlAppVoiceUrl, IReadOnlyList<string> WebPhoneMissing);

// Setup checks: the keys, what to enter in the Twilio console, whether the flows loaded, and a Twilio ping. Only for a signed-in operator, in every environment.
// (The Deepgram and OpenAI pings and the other test endpoints were moved to the archive folder.)
[ApiController]
[Route("api/setup")]
[Authorize]
public sealed class SetupController : ControllerBase
{
    private readonly SecretsCheck _secrets;
    private readonly ConfigCheck _config;
    private readonly TwilioPing _twilio;
    private readonly ILogger<SetupController> _logger;

    public SetupController(SecretsCheck secrets, ConfigCheck config, TwilioPing twilio, ILogger<SetupController> logger)
    {
        _secrets = secrets;
        _config = config;
        _twilio = twilio;
        _logger = logger;
    }

    // GET /api/setup/secrets -> [{ key, usedFor, state: "Set" | "Missing" | "LooksWrong" }]. Never the values.
    [HttpGet("secrets")]
    [RequiresPermission(Permissions.SetupManage)]
    public ActionResult<IReadOnlyList<SecretStatus>> Secrets()
    {
        var report = _secrets.Check();
        _logger.LogInformation("SECRETS checked from /api/setup/secrets: {Summary}",
            string.Join(", ", report.Select(s => $"{s.Key}={s.State}")));
        return Ok(report);
    }

    // GET /api/setup/config -> [{ key, usedFor, required, state: Set | Missing | LooksWrong | NotSet, source, shown }]: every setting this PC needs or may have, and the
    // file or variable its value comes from. Secrets are never shown; a phone number is masked and a connection is only "database X on Y".
    [HttpGet("config")]
    [RequiresPermission(Permissions.SetupManage)]
    public ActionResult<IReadOnlyList<ConfigStatus>> Config()
    {
        var report = _config.Check();
        _logger.LogInformation("CONFIG checked from /api/setup/config: {Summary}", string.Join(", ", report.Where(s => s.Required).Select(s => $"{s.Key}={s.State}")));
        return Ok(report);
    }

    // GET /api/setup/ping -> pings Twilio (reads the account and the number's webhooks). 200 when it passes, else 502.
    [HttpGet("ping")]
    [RequiresPermission(Permissions.SetupManage)]
    public async Task<ActionResult<PingResult>> PingTwilio(CancellationToken ct)
    {
        var result = await _twilio.PingAsync(ct);
        _logger.LogInformation("PING summary: {Summary}", $"{result.Service}={(result.Ok ? "ok" : "FAILED")}");
        return StatusCode(result.Ok ? StatusCodes.Status200OK : StatusCodes.Status502BadGateway, result);
    }

    // GET /api/setup/twilio -> what to enter in the Twilio console, built from PublicUrl. No call to Twilio.
    [HttpGet("twilio")]
    [RequiresPermission(Permissions.SetupManage)]
    public ActionResult<TwilioSetupReport> Twilio([FromServices] IConfiguration config, [FromServices] IOptions<TwilioOptions> options)
    {
        var o = options.Value;
        var links = TwilioLinks.From(config["PublicUrl"]);
        var report = new TwilioSetupReport(
            links.Ok, links.Problem, links.PublicUrl, links.VoiceUrl, links.StatusUrl,
            string.IsNullOrWhiteSpace(o.PhoneNumber) ? null : o.PhoneNumber.Trim(),
            !string.IsNullOrWhiteSpace(o.AccountSid), !string.IsNullOrWhiteSpace(o.AuthToken), o.ValidateSignature,
            links.ClientUrl, o.WebPhoneMissing());

        _logger.LogInformation("TWILIO setup checked: publicUrl={PublicUrl} ok={Ok} voice={Voice} number={Number} signatureCheck={Check}{Problem}",
            links.PublicUrl ?? "-", links.Ok, links.VoiceUrl ?? "-", report.PhoneNumber ?? "-", o.ValidateSignature,
            links.Problem is null ? "" : $" problem: {links.Problem}");
        return Ok(report);
    }

    // GET /api/setup/flows -> the flows that loaded, and for every file that did not, what is wrong with it.
    // Edit a file in the Flows folder and call this again: the folder is watched, no restart.
    [HttpGet("flows")]
    [RequiresPermission(Permissions.PageKnowledge)]
    public ActionResult<object> Flows([FromServices] FlowStore flows)
    {
        var loaded = flows.Names.Select(n => flows.Get(n)!).Select(b => new
        {
            name = b.Agent,
            title = b.Title,
            description = b.Description,
            organization = b.Organization,
            persona = b.Persona.Name,
            voice = b.Persona.Voice,
            completion = b.Fields.Count == 0 ? null : b.Completion.Kind,
            fields = b.Fields.Select(f => new { f.Name, f.Required, f.Kind }),
            handoffs = b.Handoffs.Select(h => h.To),
            menu = b.Menu is null ? null : new
            {
                b.Menu.Say,
                repeatKey = string.IsNullOrEmpty(b.Menu.RepeatKey) ? null : b.Menu.RepeatKey,
                options = b.Menu.Options.Select(o => new { o.Key, o.Label, o.Flow, o.Transfer, o.Say }),
            },
        });
        _logger.LogInformation("FLOWS checked from /api/setup/flows: {Count} loaded, {Problems} file(s) with problems", flows.Names.Count, flows.Problems.Count);
        return Ok(new
        {
            folder = flows.Folder,
            defaultFlow = flows.DefaultName,
            defaultLoaded = flows.Get(flows.DefaultName) is not null,
            loaded,
            problems = flows.Problems.Select(p => new { file = p.File, errors = p.Errors }),
        });
    }
}
