using Microsoft.Extensions.Options;
using IVRAgent.Application.Calendar;
using IVRAgent.Voice.Calls;
using IVRAgent.Voice.Audio;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Flows;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Listen;
using IVRAgent.Voice.Llm;
using IVRAgent.Voice.Speak;

namespace IVRAgent.Voice.Session;

// Runs one call from the moment Twilio's audio WebSocket is accepted: waits for Twilio's "start" message
// (it carries the CallSid), builds the call's own ears and mouth, and runs the session to its end.
public sealed class CallSessionFactory
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);

    private readonly IFluxSocketFactory _fluxSockets;
    private readonly IAuraSocketFactory _auraSockets;
    // The stream parameter our TwiML sets to say which flow answers this call (see TwilioController)
    public const string FlowParameter = "flow";

    private readonly IChatStreamer _chat;
    private readonly ISubmissionStore _submissions;
    private readonly IFlowLookup _flows;
    private readonly IDataAccess _data;
    private readonly CallStore _calls;
    private readonly RecordingStore _recordings;
    private readonly IOptions<DeepgramOptions> _deepgram;
    private readonly IOptions<AgentOptions> _agent;
    private readonly ILoggerFactory _logs;
    private readonly ServiceCredit _credit;
    private readonly TransferNotes _transfers;
    private readonly IMeetingScheduler? _scheduler;   // the calendar of the calls (null: none)
    private readonly SpeechCache? _speechCache;       // the audio of fixed lines, shared by every call (null: none kept)

    public CallSessionFactory(IFluxSocketFactory fluxSockets, IAuraSocketFactory auraSockets, IChatStreamer chat, ISubmissionStore submissions,
        IFlowLookup flows, CallStore calls, RecordingStore recordings, IOptions<DeepgramOptions> deepgram, IOptions<AgentOptions> agent, ILoggerFactory logs,
        IDataAccess data, ServiceCredit credit, TransferNotes transfers, IMeetingScheduler? scheduler = null, SpeechCache? speechCache = null, Reports.ReportMail? reportMail = null,
        Issues.IssueDesk? issueDesk = null)
    {
        _reportMail = reportMail;
        _issueDesk = issueDesk;
        _speechCache = speechCache;
        _scheduler = scheduler;
        _transfers = transfers;
        _credit = credit;
        _data = data;
        _fluxSockets = fluxSockets;
        _auraSockets = auraSockets;
        _chat = chat;
        _submissions = submissions;
        _flows = flows;
        _calls = calls;
        _recordings = recordings;
        _deepgram = deepgram;
        _agent = agent;
        _logs = logs;
    }

    private readonly Reports.ReportMail? _reportMail;
    private readonly Issues.IssueDesk? _issueDesk;

    public async Task<string> RunAsync(IStreamSocket socket, CancellationToken ct)
    {
        var accepted = DateTimeOffset.Now;   // the audio socket was accepted just before this
        var logger = _logs.CreateLogger<CallSessionFactory>();
        var start = await WaitForStartAsync(socket, logger, ct);
        if (start is null)
        {
            await socket.CloseAsync("no start message");
            return "no start message from Twilio";
        }

        var tag = CallTrace.Tag(start.CallSid);
        var format = AudioFormat.Phone;   // Twilio streams mu-law 8 kHz, and Flux and Aura both speak it natively
        if (start.Encoding is { } encoding && !encoding.Contains("mulaw", StringComparison.OrdinalIgnoreCase))
            logger.LogWarning("CALL [{Tag}] Twilio says the audio is {Encoding}, but mu-law is what we decode and send", tag, encoding);

        // The flow this call runs on, taken now and kept for the whole call (editing the file does not change a call
        // in progress). TwiML names it for the number that was called; none named or an unknown one: the default.
        var flow = ChooseFlow(start, tag, logger);
        if (flow is null)
        {
            // nothing says what this call is for: it is not answered (and the record says why)
            logger.LogError("CALL [{Tag}] no flow is loaded to answer this call: it is closed", tag);
            _calls.Open(start.CallSid).Fail(CallCheckpoints.Started, "no flow is loaded (see the FLOWS lines of the log)");
            await socket.CloseAsync("no flow is loaded");
            return "no flow is loaded";
        }
        logger.LogInformation("CALL [{Tag}] answered by flow \"{Flow}\" ({Persona} for {Organization})", tag, flow.Agent, flow.Persona.Name, flow.Organization);

        // The call's record: the webhook already opened it (C6, C7); a stream that arrives without one opens it here
        var trace = _calls.Open(start.CallSid);
        if (start.Parameters.ContainsKey(TransferNotes.ResumeParameter))
            trace.Continue();   // a second stream of a call that was passed to a person: it continues the first one's record
        trace.Reach(CallCheckpoints.Socket, "Twilio's audio connection was accepted", accepted);
        trace.Started(start.StreamSid, flow.Agent, flow.Persona.Name, flow.Organization, DateTimeOffset.Now);
        trace.Reach(CallCheckpoints.Started, $"stream {start.StreamSid}, media {start.Encoding ?? "?"}/{start.SampleRate?.ToString() ?? "?"}, flow {flow.Agent}");
        trace.Save();

        // Recording: on unless Agent:Recording:Enabled is false. A recorder that cannot start never stops the call.
        var recorder = _recordings.Begin(start.CallSid, tag, out var recordingProblem);
        if (recorder is null)
        {
            if (recordingProblem is not null)
                trace.Fail(CallCheckpoints.Recorded, recordingProblem);
            else
                trace.Skip(CallCheckpoints.Recorded, "recording is off (Agent:Recording:Enabled is false)");
        }

        var flux = new FluxStream(_fluxSockets, _deepgram, format, tag, _logs.CreateLogger<FluxStream>());
        var aura = new AuraStream(_auraSockets, _deepgram, format, tag, _logs.CreateLogger<AuraStream>(), flow.Persona.Voice);
        // Each call gets its own brain: its own conversation, its own memory of what the caller said
        // GPT's answer is started early when Flux thinks the turn is over (see SpeculativeChat); the connection to OpenAI is warmed now
        var chat = new SpeculativeChat(_chat, tag, _logs.CreateLogger<SpeculativeChat>());
        _ = chat.WarmAsync(ct);
        // what the call knows, for a flow's queries and database save (@callerNumber, @calledNumber, {callSid} ...)
        var context = new CallContext(tag, start.CallSid, start.Parameters.GetValueOrDefault("callerNumber"), start.Parameters.GetValueOrDefault("calledNumber"))
        {
            SharedPasscode = _agent.Value.Passcode,                 // @sharedPasscode, for the verifying queries only
            RecognizeFrom = _agent.Value.RecognizeNumberFrom,     // which client databases the number is checked in
            RecognitionTries = _agent.Value.RecognitionTries,
            RecognitionTryMs = _agent.Value.RecognitionTryMs,
        };
        var brain = new ConversationBrain(chat, _submissions, _flows, _agent.Value, flow, tag, start.CallSid, _logs.CreateLogger<ConversationBrain>(), _data, context, _scheduler) { ReportMail = _reportMail, IssueDesk = _issueDesk };
        brain.StartRecognition(ct);   // is the number that called on file? Answered while the greeting is spoken
        var session = new CallSession(start, tag, socket, flux, aura, brain, _agent.Value, _logs.CreateLogger<CallSession>(), trace, recorder, chat, _credit, _transfers, _speechCache);
        return await session.RunAsync(ct);
    }

    private Flow? ChooseFlow(StreamStart start, string tag, ILogger logger)
    {
        if (!start.Parameters.TryGetValue(FlowParameter, out var name) || string.IsNullOrWhiteSpace(name))
            return _flows.Default;
        if (_flows.Get(name) is { } flow)
            return flow;

        logger.LogWarning("CALL [{Tag}] the number's flow \"{Flow}\" is not loaded (loaded: {Loaded}), so the default flow answers",
            tag, name, string.Join(", ", _flows.Names));
        return _flows.Default;
    }

    // Twilio sends "connected", then "start" (and then media). Anything else first is ignored.
    private static async Task<StreamStart?> WaitForStartAsync(IStreamSocket socket, ILogger logger, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StartTimeout);
        try
        {
            while (await socket.ReceiveTextAsync(timeout.Token) is { } json)
            {
                var evt = MediaStreamProtocol.Parse(json);
                if (evt is StreamStart start)
                    return start;
                logger.LogDebug("CALL waiting for start, got {Event}", evt.GetType().Name);
            }
            logger.LogWarning("CALL the audio stream closed before Twilio sent its start message");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("CALL no start message from Twilio within {Seconds} s", StartTimeout.TotalSeconds);
        }
        return null;
    }
}
