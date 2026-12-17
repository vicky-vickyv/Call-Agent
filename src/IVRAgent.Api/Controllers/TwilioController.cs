using System.Globalization;
using System.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using IVRAgent.Api.Phone;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;
using IVRAgent.Application.Runtime;
using IVRAgent.Infrastructure.External.Twilio;
using IVRAgent.Voice;
using IVRAgent.Voice.Calls;
using IVRAgent.Voice.Phone;

namespace IVRAgent.Api.Controllers;

// The endpoints Twilio calls. Both are signature-checked ([TwilioWebhook]): nobody but Twilio gets through.
// Every line carries [twilio:xxxxxx], the end of the CallSid, so one call can be followed through the log.
[ApiController]
[TwilioWebhook]
[ApiExplorerSettings(IgnoreApi = true)]   // Twilio's endpoints, not ours to try from Swagger
public sealed class TwilioController : ControllerBase
{
    // Compatibility helper; call correlation is owned by CallTrace.
    public static string Tag(string? callSid) => CallTrace.Tag(callSid);

    // Twilio:AnswerWith = "link-check": proves Twilio reaches our server. The caller hears one
    // sentence, then the call ends. No Deepgram or OpenAI is used.
    public const string LinkCheckTwiml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <Response>
            <Say voice="Polly.Joanna">Hello. This is the call agent. Twilio has reached our server, so the link works. Goodbye.</Say>
            <Hangup/>
        </Response>
        """;

    private readonly TwilioOptions _twilio;
    private readonly AgentOptions _agent;
    private readonly IConfiguration _config;
    private readonly CallStore _calls;
    private readonly WebPhoneHandover _handover;
    private readonly ServiceCredit _credit;
    private readonly TransferNotes _transfers;
    private readonly ILogger<TwilioController> _logger;

    public TwilioController(IOptions<TwilioOptions> twilio, IOptions<AgentOptions> agent, IConfiguration config, CallStore calls,
        WebPhoneHandover handover, ServiceCredit credit, TransferNotes transfers, ILogger<TwilioController> logger)
    {
        _transfers = transfers;
        _credit = credit;
        _twilio = twilio.Value;
        _agent = agent.Value;
        _config = config;
        _calls = calls;
        _handover = handover;
        _logger = logger;
    }

    // Twilio:AnswerWith = "agent" (the default): Twilio opens a two-way audio WebSocket to /ws/twilio and
    // keeps the call up for as long as that WebSocket is open; closing it from our side hangs the call up.
    // <Connect><Stream> is bidirectional (we can send audio, marks and clear back); the old <Start><Stream> only listened.
    // flow: which flow answers this call. It travels as a stream <Parameter>, which reaches us in Twilio's start
    // message over the signed WebSocket (a caller cannot set it).
    // callerNumber / calledNumber: the numbers of the call, so a flow's queries can use @callerNumber and @calledNumber (a client: identity is not a number)
    // afterStreamUrl: when set, Twilio asks it what to do once our side closes the stream (a call that was passed to a person is rung there); without it the call just ends.
    // resume: this stream continues a call that was passed to a person (a parameter the session reads, TransferNotes.ResumeNobody or ResumeTalked): it does not greet again with the
    // consent line. Nobody reached: it says so and asks the callback flow's first question. The person talked: the flow asks whether that call gave the caller what they wanted.

    // recordingStatusUrl: when set, Twilio first starts recording the whole call (<Start><Recording>), and reports there when the file is ready. Only on the call's first
    // answer: the recording runs to the hang-up, through the stream, a ring to a person and a later stream. Both tracks on two channels, the silences kept, so the file's
    // times are the call's times.
    public static string StreamTwiml(string streamUrl, string? flow = null, string? callerNumber = null, string? calledNumber = null, string? afterStreamUrl = null, string? resume = null,
        string? recordingStatusUrl = null)
    {
        var parameters = new List<(string Name, string Value)>();
        if (flow is not null)
            parameters.Add(("flow", flow));
        if (!string.IsNullOrWhiteSpace(callerNumber) && !callerNumber.StartsWith("client:", StringComparison.OrdinalIgnoreCase))
            parameters.Add(("callerNumber", callerNumber.Trim()));
        if (!string.IsNullOrWhiteSpace(calledNumber) && !calledNumber.StartsWith("client:", StringComparison.OrdinalIgnoreCase))
            parameters.Add(("calledNumber", calledNumber.Trim()));
        if (!string.IsNullOrWhiteSpace(resume))
            parameters.Add((TransferNotes.ResumeParameter, resume));

        var url = SecurityElement.Escape(streamUrl);
        var lines = new List<string> { """<?xml version="1.0" encoding="UTF-8"?>""", "<Response>" };
        if (!string.IsNullOrWhiteSpace(recordingStatusUrl))
            lines.AddRange(["    <Start>",
                $"""        <Recording channels="dual" track="both" trim="do-not-trim" recordingStatusCallback="{SecurityElement.Escape(recordingStatusUrl)}" recordingStatusCallbackMethod="POST" recordingStatusCallbackEvent="completed absent"/>""",
                "    </Start>"]);
        lines.Add("    <Connect>");
        if (parameters.Count == 0)
            lines.Add($"""        <Stream url="{url}"/>""");
        else
        {
            lines.Add($"""        <Stream url="{url}">""");
            lines.AddRange(parameters.Select(p => $"""            <Parameter name="{p.Name}" value="{SecurityElement.Escape(p.Value)}"/>"""));
            lines.Add("        </Stream>");
        }
        lines.Add("    </Connect>");
        if (!string.IsNullOrWhiteSpace(afterStreamUrl))
            lines.Add($"""    <Redirect method="POST">{SecurityElement.Escape(afterStreamUrl)}</Redirect>""");
        lines.Add("</Response>");
        return string.Join("\n", lines);
    }

    // Rings the person the caller was passed to. answerOnBridge: the caller hears ringing until the person answers. callerId: what the person's phone shows (null: Twilio's default).
    // action: Twilio reports how the ring ended there (completed, no-answer, busy, failed, canceled).
    public static string TransferDialTwiml(string number, string? callerId, int ringSeconds, string resultUrl)
    {
        var caller = string.IsNullOrWhiteSpace(callerId) ? "" : $" callerId=\"{SecurityElement.Escape(callerId.Trim())}\"";
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <Response>
                <Dial{caller} timeout="{Math.Clamp(ringSeconds, 5, 120)}" answerOnBridge="true" action="{SecurityElement.Escape(resultUrl)}" method="POST">
                    <Number>{SecurityElement.Escape(number.Trim())}</Number>
                </Dial>
            </Response>
            """;
    }

    public const string HangupTwiml = """<?xml version="1.0" encoding="UTF-8"?><Response><Hangup/></Response>""";

    // A short polite message, then the call ends: said by Twilio's own voice, so it works whichever of our services is out
    public static string DeclineTwiml(string message) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <Response>
            <Say voice="Polly.Joanna">{SecurityElement.Escape(message)}</Say>
            <Hangup/>
        </Response>
        """;

    // What to answer a call with, a short name for the log, and whether Twilio records the whole call. calledNumber picks the flow (Agent:NumberFlows, else the default).
    private (string Twiml, string What, bool WholeCall) Answer(string? calledNumber, string? callerNumber = null)
    {
        if (_twilio.LinkCheckOnly)
            return (LinkCheckTwiml, "the link-check message (Twilio:AnswerWith is link-check)", false);

        // A paid service has said its credit is used up: the call is declined politely before it opens a stream and spends anything
        if (_credit.IsOut(out var service))
            return (DeclineTwiml(IVRAgent.Voice.Policy.Policy.Current.Text("unavailable")), $"the polite decline, because {service} is out of credit (declined until a call gets through again)", false);

        var links = TwilioLinks.From(_config["PublicUrl"]);
        if (!links.Ok)
            return (LinkCheckTwiml, $"the link-check message, because {links.Problem}", false);

        var flow = _agent.FlowForNumber(calledNumber);
        // only when some transfer can ring a phone does Twilio get asked what to do after the stream: without one, a call ends when the stream does, as it always did
        var after = _agent.AnyTransferReady ? links.AfterStreamUrl : null;
        var recording = _agent.Recording is { Enabled: true, WholeCall: true } ? links.RecordingStatusUrl : null;
        return (StreamTwiml(links.StreamUrl!, flow, callerNumber, calledNumber, after, recordingStatusUrl: recording),
            $"{(recording is null ? "" : "Twilio's recording of the whole call, then ")}Connect/Stream to {links.StreamUrl}{(flow is null ? "" : $" for flow \"{flow}\"")}"
            + (after is null ? "" : ", then the after-stream step (a transfer can ring a person)"), recording is not null);
    }

    // The web phone's call dials our own number, so it arrives at /twiml/voice as a real inbound call.
    // answerOnBridge: the browser hears ringing until the agent side answers. The action URL reports how
    // the dial ended (relative, so Twilio resolves it against PublicUrl/twiml/client and signs that).
    public static string DialTwiml(string number)
    {
        var n = SecurityElement.Escape(number);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <Response>
                <Dial callerId="{n}" answerOnBridge="true" action="{TwilioLinks.DialResultPath}" method="POST">


                    <Number>{n}</Number>
                </Dial>
            </Response>
            """;
    }
// The number a call is treated as coming from. A real caller: their own number. A web-phone call (from our own number, or from a
    // browser identity): Twilio:WebPhoneCallerNumber when it is set, else none.
    private string? CallerFor(string? from)
    {
        if (string.IsNullOrWhiteSpace(_twilio.WebPhoneCallerNumber))
            return from;
        var own = _twilio.PhoneNumber?.Trim();
        var webPhone = string.IsNullOrWhiteSpace(from) || from.StartsWith("client:", StringComparison.OrdinalIgnoreCase)
                       || (!string.IsNullOrEmpty(own) && string.Equals(from.Trim(), own, StringComparison.Ordinal));
        if (!webPhone)
            return from;
        _logger.LogWarning("TWILIO web phone call: Twilio:WebPhoneCallerNumber is set, so the call is treated as coming from that number (for trying only)");
        return _twilio.WebPhoneCallerNumber.Trim();
    }

    private string Field(string name) => Request.HasFormContentType ? Request.Form[name].ToString() : "";

    private bool IsOwnNumber(string? number)
    {
        static string Digits(string? n) => new((n ?? "").Where(char.IsAsciiDigit).ToArray());
        var own = Digits(_twilio.PhoneNumber);
        return own.Length > 0 && Digits(number) == own;
    }

    // What the dev phone chose for the browser's call: Twilio passes the page's connect parameters (callAs, route) as form
    // fields. Only a caller id from Twilio:WebPhoneCallers is taken; anything else is logged and left out.
    private WebPhoneCall Choose(string callSid)
    {
        var tag = CallTrace.Tag(callSid);
        var callAs = Field("callAs").Trim();
        var caller = _twilio.FindCaller(callAs);
        if (callAs.Length > 0 && caller is null)
            _logger.LogWarning("TWILIO [{Tag}] web phone asked to call as \"{CallAs}\", which is not in Twilio:WebPhoneCallers: not used", tag, Clip(callAs));

        var dials = Field("route").Trim().ToLowerInvariant() switch
        {
            WebPhoneRoutes.Agent => false,
            WebPhoneRoutes.Number => true,
            _ => _twilio.WebPhoneDialsNumber,
        };
        return caller is null
            ? new WebPhoneCall(callSid, false, null, null, dials)
            : new WebPhoneCall(callSid, true, string.IsNullOrWhiteSpace(caller.Number) ? null : caller.Number.Trim(),
                string.IsNullOrWhiteSpace(caller.Label) ? caller.Id : caller.Label.Trim(), dials);
    }

    private static string Clip(string text) => text.Length <= 60 ? text : text[..60] + "…";

    private void LogChoice(string callSid, WebPhoneCall call) =>
        _logger.LogInformation("TWILIO [{Tag}] web phone choice: calls as {CallAs}, route {Route}",
            CallTrace.Tag(callSid), call.CallerChosen ? $"\"{call.CallerLabel}\" ({(call.CallerNumber is null ? "no number" : PhoneMask.Mask(call.CallerNumber))})" : "(not chosen)",
            call.DialsNumber ? WebPhoneRoutes.Number : WebPhoneRoutes.Agent);

    // A call declined at the door never opens a stream, so nothing else ends it: its record says why (and so gets its row in the call history)
    private void RecordDecline(CallTrace trace, string what)
    {
        if (!what.StartsWith("the polite decline", StringComparison.Ordinal))
            return;
        _credit.IsOut(out var service);
        trace.Ended($"{IVRAgent.Application.Dashboard.CallEndReasons.DeclinedAtDoor}: {service} {IVRAgent.Application.Dashboard.CallEndReasons.OutOfCredit}", 0);
    }

    // POST /twiml/voice: Twilio asks what to do with a call (the number's "A call comes in" webhook)
    [HttpPost(TwilioLinks.VoicePath)]
    public ContentResult Voice()
    {
        var callSid = Field("CallSid");
        _logger.LogInformation("TWILIO [{Tag}] voice webhook: {Direction} call from {From} to {To}, status {Status}, CallSid={CallSid}",
            CallTrace.Tag(callSid), Field("Direction"), PhoneMask.Mask(Field("From")), PhoneMask.Mask(Field("To")), Field("CallStatus"), callSid);
        var trace = _calls.Open(callSid, Field("From"), Field("To"), Field("Direction"));
        trace.Reach(CallCheckpoints.Webhook, $"{Field("Direction")} call, status {Field("CallStatus")}");

        // A call from our own number is the dev phone's dial: it takes what the page chose (left by /twiml/client)
        var webPhone = IsOwnNumber(Field("From")) ? _handover.Take() : null;
        if (webPhone is not null)
        {
            _logger.LogInformation("TWILIO [{Tag}] this call is the dev phone's dial from browser call [{Browser}]", CallTrace.Tag(callSid), CallTrace.Tag(webPhone.BrowserCallSid));
            trace.WebPhone(new WebPhoneInfo(webPhone.BrowserCallSid, webPhone.CallerLabel, WebPhoneRoutes.Number));
        }
        var caller = webPhone is { CallerChosen: true } ? webPhone.CallerNumber : CallerFor(Field("From"));
        var (twiml, what, wholeCall) = Answer(Field("To"), caller);
        _logger.LogInformation("TWILIO [{Tag}] answered with {What}", CallTrace.Tag(callSid), what);
        trace.Reach(CallCheckpoints.Answered, what);
        if (wholeCall)
            trace.WholeRecordingAsked();
        RecordDecline(trace, what);
        trace.Save();
        return Content(twiml, "text/xml");
    }

    // POST /twiml/client: the web phone's TwiML App. Twilio asks what to do with the browser's call.
    [HttpPost(TwilioLinks.ClientPath)]
    public ContentResult Client()
    {
        var callSid = Field("CallSid");
        var from = Field("From");   // client:webphone-xxxxxx
        var number = _twilio.PhoneNumber?.Trim();
        var choice = Choose(callSid);
        LogChoice(callSid, choice);

        if (choice.DialsNumber && !string.IsNullOrEmpty(number))
        {
            _handover.Put(choice);   // /twiml/voice takes it for the call this dial makes
            _logger.LogInformation("TWILIO [{Tag}] web phone {From} connected; dialing {Number} so it arrives as an inbound call",
                CallTrace.Tag(callSid), from, number);
            return Content(DialTwiml(number), "text/xml");
        }

        var trace = _calls.Open(callSid, from, number, "web phone");
        trace.Reach(CallCheckpoints.Webhook, $"web phone {from}");
        trace.WebPhone(new WebPhoneInfo(callSid, choice.CallerLabel, WebPhoneRoutes.Agent));
        // the browser calls "our number": it gets that number's flow
        var (twiml, what, wholeCall) = Answer(number, choice.CallerChosen ? choice.CallerNumber : CallerFor(from));
        if (wholeCall)
            trace.WholeRecordingAsked();
        RecordDecline(trace, what);
        _logger.LogInformation("TWILIO [{Tag}] web phone {From} connected; answering it directly with {What}{Why}", CallTrace.Tag(callSid), from, what,
            choice.DialsNumber ? " (Twilio:PhoneNumber is not set)" : "");
        trace.Reach(CallCheckpoints.Answered, what);
        trace.Save();
        return Content(twiml, "text/xml");
    }

    // POST /twiml/client/dial-result: how the dial from the web phone to our number ended
    [HttpPost(TwilioLinks.DialResultPath)]
    public ContentResult DialResult()
    {
        var callSid = Field("CallSid");
        var status = Field("DialCallStatus");
        if (status == "completed")
        {
            _logger.LogInformation("TWILIO [{Tag}] web phone dial completed ({Duration} s, inbound leg {DialSid})",
                CallTrace.Tag(callSid), Field("DialCallDuration"), Field("DialCallSid"));
            return Content(HangupTwiml, "text/xml");
        }

        var error = Field("ErrorCode");
        _logger.LogWarning("TWILIO [{Tag}] web phone dial to {Number} ended {Status}{Error}. If Twilio refuses calling a number from itself, set Twilio:WebPhoneDialsNumber to false",
            CallTrace.Tag(callSid), _twilio.PhoneNumber, status, string.IsNullOrEmpty(error) ? "" : $" (Twilio error {error})");
        return Content($"""
            <?xml version="1.0" encoding="UTF-8"?>
            <Response>
                <Say voice="Polly.Joanna">The call to the agent number did not connect. Status: {SecurityElement.Escape(status)}.</Say>
                <Hangup/>
            </Response>
            """, "text/xml");
    }

    // POST /twiml/after-stream: our side closed the audio stream (the TwiML's <Redirect>). A call whose caller asked for a person is rung there; any other call ends.
    [HttpPost(TwilioLinks.AfterStreamPath)]
    public ContentResult AfterStream()
    {
        var callSid = Field("CallSid");
        var tag = CallTrace.Tag(callSid);
        var note = _transfers.Claim(callSid);
        if (note is null)
        {
            _logger.LogInformation("TWILIO [{Tag}] after the stream: no transfer was asked, the call ends", tag);
            return Content(HangupTwiml, "text/xml");
        }

        var target = _agent.TransferFor(note.Name);
        var links = TwilioLinks.From(_config["PublicUrl"]);
        if (target is not { Ready: true } || !links.Ok)
        {
            _logger.LogWarning("TWILIO [{Tag}] after the stream: the transfer \"{Name}\" cannot be rung ({Why}), the call ends", tag, note.Name,
                !links.Ok ? links.Problem : target?.NotReady ?? "it is not in the settings");
            _transfers.Finish(callSid);
            return Content(HangupTwiml, "text/xml");
        }

        var callerId = string.IsNullOrWhiteSpace(target.CallerId) ? _twilio.PhoneNumber : target.CallerId;
        _logger.LogInformation("TWILIO [{Tag}] after the stream: ringing {Label} for up to {Ring} s (caller id {CallerId})", tag, target.LabelOr(note.Name), target.RingSeconds,
            string.IsNullOrWhiteSpace(callerId) ? "Twilio's default" : PhoneMask.Mask(callerId));
        return Content(TransferDialTwiml(target.Number, callerId, target.RingSeconds, links.TransferResultUrl!), "text/xml");
    }

    // POST /twiml/transfer-result: the ring to the person ended (the <Dial action>). Spoken to, the satisfaction flow asks the caller whether that call gave them what they
    // wanted (no such flow in the settings: the call ends); not answered, busy or failed, the caller is told and the callback flow takes their details.
    [HttpPost(TwilioLinks.TransferResultPath)]
    public ContentResult TransferResult()
    {
        var callSid = Field("CallSid");
        var tag = CallTrace.Tag(callSid);
        var status = Field("DialCallStatus");
        var seconds = Field("DialCallDuration");
        var note = _transfers.Finish(callSid);
        var trace = _calls.Open(callSid, Field("From"), Field("To"), Field("Direction"));
        var shownStatus = string.IsNullOrWhiteSpace(status) ? "unknown" : status;
        trace.TransferResult(shownStatus, seconds);

        var links = TwilioLinks.From(_config["PublicUrl"]);
        if (status == "completed")
        {
            var afterFlow = _agent.AfterTransferFlow?.Trim();
            if (string.IsNullOrEmpty(afterFlow) || note is null || !links.Ok || _credit.IsOut(out _))
            {
                _logger.LogInformation("TWILIO [{Tag}] the person talked to the caller for {Seconds} s: the call ends", tag, seconds);
                return Content(HangupTwiml, "text/xml");
            }
            _logger.LogInformation("TWILIO [{Tag}] the person talked to the caller for {Seconds} s: the flow \"{Flow}\" asks whether that call gave them what they wanted", tag, seconds, afterFlow);
            trace.TransferResumes();
            return Content(StreamTwiml(links.StreamUrl!, afterFlow, note.CallerNumber, note.CalledNumber, resume: TransferNotes.ResumeTalked), "text/xml");
        }

        var nobody = IVRAgent.Voice.Policy.Policy.Current.Text("transferNobody");   // the goodbye when there is nothing to resume
        var errorCode = Field("ErrorCode");
        var canResume = note is not null && links.Ok && !_credit.IsOut(out _);
        _logger.LogWarning("TWILIO [{Tag}] the person was not reached ({Status}{Error}): {Next}", tag, shownStatus,
            string.IsNullOrEmpty(errorCode) ? "" : $", Twilio error {errorCode}",
            canResume ? $"the caller is told and the flow \"{_agent.CallbackFlow}\" takes their details" : "the caller is told and the call ends");
        if (!canResume)
            return Content(DeclineTwiml(nobody), "text/xml");
        trace.TransferResumes();
        return Content(StreamTwiml(links.StreamUrl!, string.IsNullOrWhiteSpace(_agent.CallbackFlow) ? null : _agent.CallbackFlow.Trim(), note!.CallerNumber, note.CalledNumber, resume: TransferNotes.ResumeNobody), "text/xml");
    }

    // POST /twiml/recording-status: Twilio's recording of the whole call is ready ("completed"), or Twilio heard nothing ("absent"). It comes after the call has ended, so it changes
    // the saved record (CallStore.Change); a call this app does not know is left alone, and no record is started for it. The log never has the recording's link.
    [HttpPost(TwilioLinks.RecordingStatusPath)]
    public IActionResult RecordingStatus()
    {
        var callSid = Field("CallSid");
        var tag = CallTrace.Tag(callSid);
        var report = new WholeCallReport(Blank(Field("RecordingSid")), Blank(Field("RecordingStatus")), TwilioTime(Field("RecordingStartTime")),
            double.TryParse(Field("RecordingDuration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : null,
            int.TryParse(Field("RecordingChannels"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var channels) ? channels : null,
            Blank(Field("ErrorCode")));

        string outcome = "";
        if (_calls.Change(callSid, r => outcome = WholeCallRecording.Apply(r, report, DateTimeOffset.UtcNow)))
            _logger.LogInformation("TWILIO [{Tag}] recording of the whole call: {Outcome}", tag, outcome);
        else
            _logger.LogWarning("TWILIO [{Tag}] Twilio reported a recording ({Status}) of a call this app does not know: left alone", tag, report.Status ?? "no status");
        return Ok();   // Twilio only needs to know it arrived: anything else would make it send the report again
    }

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Twilio's times are RFC 1123 ("Mon, 23 Nov 2026 09:00:56 +0000"); null when there is none or it cannot be read
    public static DateTimeOffset? TwilioTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = System.Text.RegularExpressions.Regex.Replace(value.Trim(), @"([+-]\d{2})(\d{2})$", "$1:$2");   // +0000 as +00:00
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUniversalTime() : null;
    }

    // POST /twilio/status: Twilio reports how a call went (the number's "Call status changes" webhook):
    // initiated, ringing, in-progress, completed, or busy / no-answer / failed / canceled
    [HttpPost(TwilioLinks.StatusPath)]
    public IActionResult Status()
    {
        var callSid = Field("CallSid");
        var status = Field("CallStatus");
        var duration = Field("CallDuration");
        var error = Field("ErrorCode");

        if (status is "busy" or "no-answer" or "failed" or "canceled")
            _logger.LogWarning("TWILIO [{Tag}] call status {Status}{Error}", CallTrace.Tag(callSid), status,
                string.IsNullOrEmpty(error) ? "" : $" (Twilio error {error}: see console.twilio.com > Monitor > Logs > Errors)");
        else
            _logger.LogInformation("TWILIO [{Tag}] call status {Status}{Duration}", CallTrace.Tag(callSid), status,
                string.IsNullOrEmpty(duration) ? "" : $", lasted {duration} s");

        // Twilio has the last word on how the call went; a call we never heard of (it was refused before the webhook) gets a record too
        var trace = _calls.Open(callSid, Field("From"), Field("To"), Field("Direction"));
        trace.TwilioStatus(status, duration, error);
        trace.Save();
        return Ok();
    }
}
