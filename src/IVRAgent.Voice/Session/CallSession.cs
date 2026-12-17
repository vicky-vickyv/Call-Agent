using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using IVRAgent.Voice.Calls;
using IVRAgent.Voice.Audio;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Listen;
using IVRAgent.Voice.Llm;
using IVRAgent.Voice.Speak;

namespace IVRAgent.Voice.Session;

// One phone call: Twilio's audio stream, the ears (Flux), the brain (GPT) and the mouth (Aura), on ONE
// event loop. Everything that happens (a Twilio message, a Flux turn, a finished reply, a timer) becomes an
// event in one queue and is handled one at a time, so the call's state needs no locks. The slow work (GPT
// and Aura) runs on its own task and reports back with an event.
//
//   greeting -> listen -> caller finishes a turn (Flux EndOfTurn) -> GPT streams the reply -> each sentence
//   goes to Aura as it completes -> audio goes to Twilio in small frames -> a mark follows the last frame
//   and comes back when the caller has heard it -> listen ...
//
// While the agent is speaking (and for EchoTailMs after) the caller's words are checked against the barge-in
// rules (BargeIn.cs, Agent:BargeIn): words that pass stop the agent at once (Twilio drops the audio it had
// queued) and the end of that turn is answered; anything else (an echo, a stray word, noise) is ignored and
// logged. A turn that ends while GPT has not produced any audio yet is joined with the next words instead,
// so a caller who adds "...on Tuesday" is not answered twice.
//
// The log tells the whole story, every line tagged [twilio:xxxxxx]:
//   CALL started / ending / ended     TURN heard / ignored       BRAIN what was heard and answered
//   TURN_TIMING end of turn -> first audio, in ms                PLAYED the caller heard the reply
// plus the STT, LLM and TTS lines of each component.
public sealed partial class CallSession
{
    private abstract record Evt;
    private sealed record FromTwilio(StreamEvent Event) : Evt;
    private sealed record FromFlux(FluxTurnInfo Turn) : Evt;
    private sealed record FluxEnded(string Reason) : Evt;
    private sealed record TwilioClosed(string Reason) : Evt;
    private sealed record ReplyFinished(Reply Reply, Exception? Error) : Evt;
    private sealed record EndNow(string Reason) : Evt;
    private sealed record OutOfCredit(VoiceServiceException Error) : Evt;
    private sealed record Tick : Evt;
    private sealed record MenuKeyReady(string Key, FlowMenu Menu, int Generation) : Evt;   // a menu key that waited for the number to be looked up

    private enum ReplyKind { Greeting, Llm, Goodbye, Fallback, Menu }

    private sealed class Reply
    {
        public required int Gen { get; init; }
        public required ReplyKind Kind { get; init; }
        public string? FixedText { get; init; }
        public bool Cacheable { get; init; }                 // a fixed line whose audio may be kept and played again (SpeechCache)
        public string? EndReason { get; init; }              // Goodbye: why the call is ending
        public BrainReply? Brain { get; set; }               // Llm: what the brain did in this reply
        public required CancellationTokenSource Cts { get; init; }
        public long EotAt { get; init; }
        public string Trigger { get; init; } = "";         // what started it: greeting, speech, keys, menu ...
        public int CallerChars { get; init; }
        public double? Confidence { get; init; }
        public volatile bool AudioStarted;
        public bool Done;
        public bool Cancelled;
        public bool Interrupted;                             // stopped by a key press or by the caller's speech (the audio Twilio had queued was dropped)
        public string? InterruptedBy;                        // what stopped it: "a key press" or "the caller's speech"
        public string? MarkName;
        public long? FirstTokenAt;
        public long? FirstSentenceAt;
        public long? FirstAudioSentAt;
        public string ReplyText = "";
        public volatile string SentText = "";               // the sentences handed to the voice so far (a reply cut off keeps them in the transcript)
        public SpeakResult? Result;
        public bool FromCache;                              // its audio was kept from an earlier call: nothing was asked of the voice
        public Task? Task { get; set; }
    }

    private readonly StreamStart _start;
    private readonly string _tag;
    private readonly IStreamSocket _socket;
    private readonly FluxStream _flux;
    private readonly AuraStream _aura;
    private readonly ConversationBrain _brain;
    private readonly AgentOptions _options;
    private readonly ILogger _logger;
    private readonly CallTrace _trace;
    private readonly CallRecorder? _recorder;
    private readonly SpeculativeChat? _speculative;
    private readonly KeypadInput _keypad;
    private readonly ServiceCredit _credit;
    private readonly TransferNotes? _transfers;
    private readonly SpeechCache? _speechCache;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly long _clockStartTs = Stopwatch.GetTimestamp();   // the brain's steps carry Stopwatch timestamps: this turns them into milliseconds of the call
    private readonly Channel<Evt> _events = Channel.CreateUnbounded<Evt>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // owned by the event loop
    private CancellationToken _ct;
    private Reply? _reply;
    private int _generation;
    private int _turnCount;
    private int _ignoredTurns;
    private int _failures;
    private int _replyCount;
    private Reply? _greeting;
    private bool _goodbyeStarted;
    private string? _endReason;
    private long _lastActivityAt;
    private int _stillThereAsks;      // how often a quiet caller has been asked whether they are there, since they were last heard
    private readonly TaskCompletionSource _callerAudio = new(TaskCreationOptions.RunContinuationsAsynchronously);   // the caller's first audio arrived: their side of the line is open
    private bool _personalGreeting;   // the greeting names the caller: its text stays out of the log
    private bool _bargedIn;           // the caller's speech has just stopped the agent: the end of that turn is answered (not ignored as the agent's echo)
    private readonly HashSet<int> _loggedTurns = [];            // replies whose row is in the call's record
    private readonly Dictionary<int, long> _playedEarly = new();   // a mark that came back before its reply's row was written

    // written by reply tasks, read by the event loop
    private long _playbackEndsAt;
    private long _framesIn, _bytesIn, _framesOut, _bytesOut;

    public CallSession(StreamStart start, string tag, IStreamSocket socket, FluxStream flux, AuraStream aura,
        ConversationBrain brain, AgentOptions options, ILogger logger, CallTrace? trace = null, CallRecorder? recorder = null, SpeculativeChat? speculative = null,
        ServiceCredit? credit = null, TransferNotes? transfers = null, SpeechCache? speechCache = null)
    {
        _speechCache = speechCache;   // the audio of fixed lines spoken before (null: every line is asked of the voice)
        _transfers = transfers;   // where a call passed to a person leaves its note for Twilio's next request (null: this call cannot be passed on)
        _credit = credit ?? new ServiceCredit();   // shared by all calls in the application; a call built without one only knows its own
        _start = start;
        _tag = tag;
        _socket = socket;
        _flux = flux;
        _aura = aura;
        _brain = brain;
        _options = options;
        _logger = logger;
        _trace = trace ?? CallTrace.Off;   // the call's record: checkpoints, transcript, collected data
        _recorder = recorder;              // the call's recording (null: not recorded)
        _speculative = speculative;        // starts GPT's answer when Flux thinks the turn is over (null: never early)
        if (speculative is not null)       // one that is thrown away is still paid for: it goes into the call's record, and so into its cost
            speculative.ThrownAway = used => _trace.Step(new StepLogEntry(_generation, "llm_request", Now, 0, "an early answer that was thrown away",
                PromptTokens: used.Prompt, CachedTokens: used.Cached, CompletionTokens: used.Completion, Model: used.Model));
        _keypad = new KeypadInput(options.KeypadPauseMs);   // the keys the caller presses, collected into entries
        _brain.KeytermsLearned += _flux.SetKeyterms;        // the names in the caller's own data (their projects) reach the ears once the caller is verified
    }

    private long Now => _clock.ElapsedMilliseconds;

    // Runs the call to its end; returns why it ended. Closing the WebSocket at the end hangs the call up.
    public async Task<string> RunAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ct = cts.Token;
        _logger.LogInformation("CALL [{Tag}] started: stream {StreamSid}, CallSid {CallSid}, media {Encoding}/{Rate}",
            _tag, _start.StreamSid, _start.CallSid, _start.Encoding ?? "?", _start.SampleRate?.ToString() ?? "?");

        var receive = Task.Run(() => ReceiveLoopAsync(cts.Token));
        Task? turns = null, ticks = null;
        try
        {
            // Both connections are opened at once, before the greeting. The greeting needs only the voice, so it starts as soon
            // as THAT is ready: Flux often takes longer to connect (2.0 s against 0.9 s seen), and the caller would hear
            // nothing meanwhile. What the caller says before Flux is up is held (FluxStream.SendAudio) and sent when it connects.
            var ears = ConnectEarsAsync(cts.Token);
            var mouth = ConnectMouthAsync(cts.Token);

            // who is calling is known (or not) before the first word: the lookup started with the call and takes about 20 ms, while the voice connects
            await _brain.WaitForRecognitionAsync(TimeSpan.FromMilliseconds(_options.RecognitionWaitMs), cts.Token);
            var greeting = GreetingText();   // the flow's own greeting (or the Agent settings'), after the consent line when recording
            // a greeting whose audio is in the cache (an earlier call said it) plays at once, while the voice is still connecting
            var early = _speechCache is not null && !_personalGreeting && _speechCache.TryGet(_aura.Voice, greeting, out _);
            if (early)
            {
                await WaitForCallerAudioAsync(cts.Token);
                _lastActivityAt = Now;
                StartReply(ReplyKind.Greeting, greeting);
                _logger.LogInformation("CALL [{Tag}] the greeting plays from the cache after {Ms} ms, while the voice connects", _tag, Now);
            }

            try
            {
                await mouth;
            }
            catch
            {
                try { await ears; } catch { /* the voice's failure is the one that is reported */ }
                throw;
            }
            _logger.LogInformation("CALL [{Tag}] the voice is ready after {Ms} ms{Ears}", _tag, Now,
                ears.IsCompletedSuccessfully ? ", and so are the ears" : ": the greeting starts while the ears are still connecting");

            turns = Task.Run(() => ReadTurnsAsync(cts.Token));
            ticks = Task.Run(() => TickLoopAsync(cts.Token));
            _ = WatchEarsAsync(ears);
            if (!early)
            {
                await WaitForCallerAudioAsync(cts.Token);
                _lastActivityAt = Now;
                StartReply(ReplyKind.Greeting, greeting);
            }
            await MainLoopAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            _endReason ??= "cancelled: the app is shutting down or the connection was aborted";
        }
        catch (VoiceServiceException ex)
        {
            if (ex.OutOfCredit)
                _credit.MarkOut(ex.Service, _options.OutOfCreditHoldMs);   // nothing could be said: the calls after this one are declined at the door
            _endReason ??= $"{IVRAgent.Application.Dashboard.CallEndReasons.CouldNotStart}: {ex.Message}";
            _logger.LogError("CALL [{Tag}] {Reason}", _tag, _endReason);
        }
        catch (Exception ex)
        {
            _endReason ??= $"{IVRAgent.Application.Dashboard.CallEndReasons.UnexpectedError}: {ex.Message}";
            _logger.LogError(ex, "CALL [{Tag}] unexpected error", _tag);
        }
        finally
        {
            var reason = _endReason ??= "ended";

            _speculative?.Cancel("the call is over");

            // a reply still being spoken when the call ended: the transcript keeps what of it went out (the loop that would finish it has stopped)
            if (_reply is { Done: false } unfinished)
            {
                try { RecordCutOff(unfinished, "the call ended while it was being spoken"); }
                catch (Exception ex) { _logger.LogWarning(ex, "CALL [{Tag}] the cut-off reply could not be noted: the call's record is completed without it", _tag); }   // never stops the record from being saved or the call from being closed
            }

            // The call's record is completed first: the reason is known now, and closing the connections below can
            // take seconds when the other side has gone away. The file must not wait for that.
            _trace.Counters(Counts());
            _trace.Collected(_brain.State());
            _trace.Ended(reason, _clock.Elapsed.TotalSeconds);
            _trace.Save();
            FinishRecording();

            await _socket.CloseAsync("call ended");              // hangs the call up
            await Task.WhenAny(receive, Task.Delay(_options.CloseWaitMs));       // let Twilio's close frame arrive
            try { _reply?.Cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Cancel();
            foreach (var task in new[] { receive, turns, ticks, _reply?.Task })
                if (task is not null)
                    try { await task; } catch { /* already reported */ }
            await _flux.DisposeAsync();
            await _aura.DisposeAsync();
            _brain.DiscardFlows();   // the record is saved and no reply is running: nothing any flow held is kept

            _logger.LogInformation(
                "CALL [{Tag}] ended: {Reason} | {Seconds:0.0} s, caller turns {Turns} ({Ignored} ignored while the agent spoke), audio in {FramesIn} frames / {BytesIn} bytes, out {FramesOut} frames / {BytesOut} bytes",
                _tag, reason, _clock.Elapsed.TotalSeconds, _turnCount, _ignoredTurns,
                Interlocked.Read(ref _framesIn), Interlocked.Read(ref _bytesIn), Interlocked.Read(ref _framesOut), Interlocked.Read(ref _bytesOut));
        }
        return _endReason!;
    }

    // What the agent says first: when the call is recorded, the consent line comes before the greeting
    // The greeting is not spoken into a line that is not open yet (Agent:GreetingWaitMs): on a web call the caller's side opened up to 3 s after the stream, and the first words were lost
    private async Task WaitForCallerAudioAsync(CancellationToken ct)
    {
        var left = _options.GreetingWaitMs - Now;
        if (_options.GreetingWaitMs > 0 && left > 0 && !_callerAudio.Task.IsCompleted)
            await Task.WhenAny(_callerAudio.Task, Task.Delay(TimeSpan.FromMilliseconds(left), ct));
        ct.ThrowIfCancellationRequested();
    }

    private string GreetingText()
    {
        // a call that was passed to a person who talked to the caller: the flow asks whether that call gave them what they wanted (no consent line again)
        if (_start.Parameters.TryGetValue(TransferNotes.ResumeParameter, out var resumed) && resumed == TransferNotes.ResumeTalked)
        {
            _logger.LogInformation("CALL [{Tag}] this stream continues a call after the person talked to the caller: it asks whether that call was what they wanted", _tag);
            return _brain.Greeting;
        }
        // a call that was passed to a person who was not reached: no new greeting, no second consent line (it was said when the call began); say so and carry on
        if (resumed is not null)
        {
            var next = _brain.OpeningQuestion();
            if (string.IsNullOrWhiteSpace(next) && _brain.Menu is not null)
                next = _brain.MenuSay();
            _logger.LogInformation("CALL [{Tag}] this stream continues a call that was passed to a person who was not reached: no new greeting", _tag);
            return $"{Policy.Policy.Current.Text("transferNobody")} {next}".Trim();
        }
        var greeting = _brain.OpeningGreeting(out _personalGreeting);
        if (_personalGreeting)
            _logger.LogInformation("CALL [{Tag}] greeting for a known caller", _tag);
        if (_brain.MenuSay() is { Length: > 0 } menuSay)
            greeting = $"{greeting} {menuSay}";   // the keypad menu is part of the same first reply
        var consent = (_options.Recording.ConsentLine ?? Policy.Policy.Current.Text("consent")).Trim();
        return _recorder is null || string.IsNullOrEmpty(consent) ? greeting : $"{consent} {greeting}";
    }

    // The call is over: the recording is closed and named in the call's record (C19)
    private void FinishRecording()
    {
        if (_recorder is null)
            return;
        try
        {
            var result = _recorder.Complete();
            if (result is not null)
            {
                _trace.Recording(new RecordingInfo(result.FileName, result.Seconds, result.Bytes));
                _trace.Reach(CallCheckpoints.Recorded, $"{result.FileName}: {result.Seconds} s, {result.Bytes / 1024} KB");
                _logger.LogInformation("RECORDING [{Tag}] saved {File}: {Seconds} s, {Kb} KB", _tag, result.FileName, result.Seconds, result.Bytes / 1024);
            }
            else if (_recorder.Failure is { } failure)
            {
                _trace.Fail(CallCheckpoints.Recorded, $"the recording stopped: {failure}");
            }
            else
            {
                _trace.Skip(CallCheckpoints.Recorded, "nothing was recorded (the call carried no audio)");
            }
        }
        catch (Exception ex)
        {
            _trace.Fail(CallCheckpoints.Recorded, $"the recording could not be finished: {ex.Message}");
        }
        finally
        {
            _recorder.Dispose();
        }
        _trace.Save();
    }

    // The ears finish connecting while the greeting plays: say so, or end the call if they could not
    private async Task WatchEarsAsync(Task ears)
    {
        try
        {
            await ears;
            _logger.LogInformation("CALL [{Tag}] ready after {Ms} ms: ears and mouth connected", _tag, Now);
        }
        catch (OperationCanceledException)
        {
            // call over
        }
        catch (VoiceServiceException ex) when (ex.OutOfCredit)
        {
            Post(new OutOfCredit(ex));   // the voice works, so the caller can still be told
        }
        catch (Exception ex)
        {
            Post(new EndNow($"could not start: {ex.Message}"));
        }
    }

    // Both connections open at once; each says when it was ready, or what stopped it
    private async Task ConnectEarsAsync(CancellationToken ct)
    {
        try
        {
            await _flux.ConnectAsync(ct);
            _trace.Reach(CallCheckpoints.Ears, $"{Now} ms after the call started");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trace.Fail(CallCheckpoints.Ears, ex.Message);
            throw;
        }
    }

    private async Task ConnectMouthAsync(CancellationToken ct)
    {
        try
        {
            await _aura.WarmAsync(ct);
            _trace.Reach(CallCheckpoints.Mouth, $"{Now} ms after the call started");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _trace.Fail(CallCheckpoints.Mouth, ex.Message);
            throw;
        }
    }

    private CallCounters Counts() => new(Interlocked.Read(ref _framesIn), Interlocked.Read(ref _bytesIn), Interlocked.Read(ref _framesOut),
        Interlocked.Read(ref _bytesOut), _turnCount, _ignoredTurns, _replyCount, _failures, _keypad.Pressed);

    // ── the event loop ────────────────────────────────────────────────────────

    private async Task MainLoopAsync(CancellationToken ct)
    {
        await foreach (var evt in _events.Reader.ReadAllAsync(ct))
        {
            try
            {
                Handle(evt);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CALL [{Tag}] error handling {Event}", _tag, evt.GetType().Name);
            }
            if (_endReason is not null)
                break;
        }
    }

    private void Post(Evt evt) => _events.Writer.TryWrite(evt);

    private void Handle(Evt evt)
    {
        switch (evt)
        {
            case FromTwilio t: OnTwilio(t.Event); break;
            case FromFlux f: OnTurn(f.Turn); break;
            case ReplyFinished r: OnReplyFinished(r.Reply, r.Error); break;
            case Tick: OnTick(); break;
            case MenuKeyReady k:
                if (k.Generation == _generation)   // nothing else has answered meanwhile (a second press, the caller speaking)
                    OnMenuKey(k.Key, k.Menu, waited: true);
                break;
            case EndNow e: End(e.Reason); break;
            case OutOfCredit c: DeclineForCredit(c.Error); break;
            case FluxEnded f: End($"speech recognition ended: {f.Reason}"); break;
            case TwilioClosed c: End(c.Reason); break;
        }
    }

    private void End(string reason)
    {
        if (_endReason is not null)
            return;
        _endReason = reason;
        _logger.LogInformation("CALL [{Tag}] ending: {Reason}", _tag, reason);
    }

    // ── Twilio ────────────────────────────────────────────────────────────────

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _socket.ReceiveTextAsync(ct) is { } json)
            {
                var evt = MediaStreamProtocol.Parse(json);
                if (evt is StreamMedia { Track: null or "inbound" })
                    _callerAudio.TrySetResult();
                Post(new FromTwilio(evt));
            }
            Post(new TwilioClosed("the caller hung up (Twilio closed the audio stream)"));
        }
        catch (OperationCanceledException)
        {
            // call over
        }
        catch (Exception ex)
        {
            Post(new TwilioClosed($"the audio stream failed: {ex.Message}"));
        }
    }

    private void OnTwilio(StreamEvent evt)
    {
        switch (evt)
        {
            case StreamMedia { Track: null or "inbound" } media:
                if (Interlocked.Increment(ref _framesIn) == 1)
                {
                    _logger.LogInformation("CALL [{Tag}] first caller audio frame at {Ms} ms", _tag, Now);
                    _trace.Reach(CallCheckpoints.CallerAudio, $"{Now} ms after the call started");
                }
                Interlocked.Add(ref _bytesIn, media.Audio.Length);
                _recorder?.AddCaller(media.Audio, media.TimestampMs, Now);
                _flux.SendAudio(media.Audio);
                break;

            case StreamMark mark:
                OnMark(mark.Name);
                break;

            case StreamStop stop:
                End($"the caller hung up (Twilio stopped the stream{(stop.Reason is null ? "" : ": " + stop.Reason)})");
                break;

            case StreamDtmf dtmf:
                OnKey(dtmf.Digit);
                break;
        }
    }

    // The mark after a reply comes back when Twilio has played everything before it
    private void OnMark(string name)
    {
        var estimate = Volatile.Read(ref _playbackEndsAt);
        Volatile.Write(ref _playbackEndsAt, Now);
        _lastActivityAt = Now;
        _logger.LogInformation("PLAYED [{Tag}] the caller heard {Mark} (estimated end was {Estimate} ms away)", _tag, name, estimate - Now);
        if (name.Length > 1 && name[0] == 'r' && int.TryParse(name.AsSpan(1), out var heardTurn))
        {
            if (_loggedTurns.Contains(heardTurn))
                _trace.Played(heardTurn, Now);
            else
                _playedEarly[heardTurn] = Now;
        }
        if (_greeting is { MarkName: { } greetingMark, Interrupted: false } && greetingMark == name)   // a greeting a key cut short was not heard
            _trace.Reach(CallCheckpoints.Greeted, $"{Now} ms after the call started");
        AnswerKeptWords(name);
    }

    private async ValueTask SendToTwilioAsync(string json)
    {
        await _sendLock.WaitAsync(_ct);
        try
        {
            await _socket.SendTextAsync(json, _ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
