using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using IVRAgent.Infrastructure.External.Twilio;

namespace IVRAgent.Api.Phone;

// Put on every endpoint Twilio calls. Lets the request through only when its X-Twilio-Signature matches
// PublicUrl + path + form fields under our AuthToken; otherwise 403 (or 503 when we are not configured),
// with a TWILIO line in the log that says what to fix.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class TwilioWebhookAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var options = services.GetRequiredService<IOptions<TwilioOptions>>().Value;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("IVRAgent.Api.Phone.TwilioWebhook");
        var path = http.Request.Path.Value;

        if (!options.ValidateSignature)
        {
            logger.LogWarning("TWILIO {Path} accepted WITHOUT a signature check (Twilio:ValidateSignature is false)", path);
            await next();
            return;
        }

        var links = TwilioLinks.From(services.GetRequiredService<IConfiguration>()["PublicUrl"]);
        if (!links.Ok)
        {
            logger.LogWarning("TWILIO rejected {Path} (503): {Problem}", path, links.Problem);
            context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            return;
        }
        if (string.IsNullOrWhiteSpace(options.AuthToken))
        {
            logger.LogWarning("TWILIO rejected {Path} (503): Twilio:AuthToken is missing, so the signature cannot be checked", path);
            context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            return;
        }

        var form = new List<KeyValuePair<string, string>>();
        if (http.Request.HasFormContentType)
            foreach (var (name, values) in await http.Request.ReadFormAsync(http.RequestAborted))
                foreach (var value in values)
                    form.Add(new(name, value ?? ""));

        var urls = TwilioSignature.CandidateUrls(links.PublicUrl!, http.Request.Path + http.Request.QueryString);
        if (!TwilioSignature.IsValid(options.AuthToken.Trim(), http.Request.Headers["X-Twilio-Signature"], urls, form))
        {
            var hasSignature = !string.IsNullOrEmpty(http.Request.Headers["X-Twilio-Signature"]);
            logger.LogWarning(hasSignature
                    ? "TWILIO rejected {Path} (403): the signature does not match {Url}. The webhook address in the Twilio console must be exactly this (PublicUrl + path), and Twilio:AuthToken must be this account's token"
                    : "TWILIO rejected {Path} (403): no X-Twilio-Signature header, so this did not come from Twilio (expected for {Url})",
                path, urls[0]);
            context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
            return;
        }

        logger.LogDebug("TWILIO {Path} signature OK", path);
        await next();
    }
}
