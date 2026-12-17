using Microsoft.Extensions.Options;
using IVRAgent.Infrastructure.External.Twilio;
using IVRAgent.Voice.Session;

namespace IVRAgent.Api.Phone;

// /ws/twilio: the audio WebSocket Twilio opens for <Connect><Stream>. Only Twilio may connect: the handshake
// carries an X-Twilio-Signature over the address Twilio was given. A refused connection costs nothing:
// no Deepgram or OpenAI call is made before the signature and the call limit have passed.
public static class TwilioStreamEndpoint
{
    public static IEndpointConventionBuilder MapTwilioStream(this IEndpointRouteBuilder app) =>
        app.Map(TwilioLinks.StreamPath, HandleAsync);

    private static async Task HandleAsync(HttpContext http, IOptions<TwilioOptions> twilio, IConfiguration config,
        CallSessionFactory sessions, CallLimiter limiter, ILoggerFactory logs)
    {
        var logger = logs.CreateLogger("IVRAgent.Api.Phone.TwilioStream");
        if (!http.WebSockets.IsWebSocketRequest)
        {
            logger.LogWarning("TWILIO {Path} was called without a WebSocket upgrade; it is only for Twilio's <Stream>", http.Request.Path.Value);
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var refused = Authorize(http, twilio.Value, config, logger);
        if (refused != 0)
        {
            http.Response.StatusCode = refused;
            return;
        }

        if (!limiter.TryEnter())
        {
            logger.LogWarning("TWILIO refused an audio stream (503): {Active} calls are already running (Agent:MaxConcurrentCalls)", limiter.Active);
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        try
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            logger.LogInformation("TWILIO audio stream accepted ({Active} call(s) running)", limiter.Active);
            await sessions.RunAsync(new WebSocketStreamSocket(socket), http.RequestAborted);
        }
        finally
        {
            limiter.Exit();
        }
    }

    // 0 = let it through, otherwise the HTTP status to answer
    private static int Authorize(HttpContext http, TwilioOptions options, IConfiguration config, ILogger logger)
    {
        if (!options.ValidateSignature)
        {
            logger.LogWarning("TWILIO audio stream accepted WITHOUT a signature check (Twilio:ValidateSignature is false)");
            return 0;
        }

        var links = TwilioLinks.From(config["PublicUrl"]);
        if (!links.Ok)
        {
            logger.LogWarning("TWILIO refused the audio stream (503): {Problem}", links.Problem);
            return StatusCodes.Status503ServiceUnavailable;
        }
        if (string.IsNullOrWhiteSpace(options.AuthToken))
        {
            logger.LogWarning("TWILIO refused the audio stream (503): Twilio:AuthToken is missing, so the signature cannot be checked");
            return StatusCodes.Status503ServiceUnavailable;
        }

        var signature = http.Request.Headers["X-Twilio-Signature"].ToString();
        var urls = TwilioSignature.WebSocketCandidateUrls(links.PublicUrl!, TwilioLinks.StreamPath);
        if (TwilioSignature.IsValid(options.AuthToken.Trim(), signature, urls, []))
            return 0;

        logger.LogWarning(signature.Length == 0
                ? "TWILIO refused the audio stream (403): no X-Twilio-Signature header, so this did not come from Twilio (expected a signature over {Url})"
                : "TWILIO refused the audio stream (403): the signature does not match {Url}. PublicUrl must be the address Twilio was given and Twilio:AuthToken this account's token",
            urls[0]);
        return StatusCodes.Status403Forbidden;
    }
}
