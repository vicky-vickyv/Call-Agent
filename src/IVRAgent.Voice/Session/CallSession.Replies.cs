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

// A reply: GPT -> sentences -> Aura -> Twilio, what is recorded of it, what happens when it fails, and the timers (an idle caller,
// the call's length limit). Part of CallSession (CallSession.cs).
public sealed partial class CallSession
{
    // ── a reply: GPT -> sentences -> Aura -> Twilio ───────────────────────────

    private void StartReply(ReplyKind kind, string? fixedText = null, string? endReason = null, string? trigger = null, int callerChars = 0, double? confidence = null)
    {
        _bargedIn = false;   // something else answers now (a key, a timer): a barge-in that has not ended its turn yet is no longer waiting to be answered
        var reply = new Reply
        {
            Gen = ++_generation,
            Kind = kind,
            FixedText = fixedText,
            EndReason = endReason,
            Trigger = trigger ?? kind switch { ReplyKind.Greeting => "greeting", ReplyKind.Menu => "menu key", ReplyKind.Fallback => "failure", ReplyKind.Goodbye => "timer", _ => "speech" },
            CallerChars = callerChars,
            Confidence = confidence,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_ct),
            EotAt = Now,
            Cacheable = fixedText is not null && kind != ReplyKind.Llm && !(kind == ReplyKind.Greeting && _personalGreeting),   // a fixed line, but never one that names the caller
        };
        if (kind == ReplyKind.Llm)
            reply.Brain = new BrainReply { OnFirstText = () => reply.FirstTokenAt ??= Now, OnFirstSentence = () => reply.FirstSentenceAt ??= Now };
        _reply = reply;
        if (kind == ReplyKind.Greeting)
            _greeting = reply;
        reply.Task = Task.Run(() => RunReplyAsync(reply));
    }

    private async Task RunReplyAsync(Reply reply)
    {
        Exception? error = null;
        try
        {
            // a fixed line spoken before plays from the cache: no request to the voice, so no wait for its first audio
            var keep = reply.FixedText is { } line && reply.Cacheable && _speechCache is not null ? line : null;
            if (keep is not null && _speechCache!.TryGet(_aura.Voice, keep, out var cached))
            {
                reply.SentText = keep.Trim();
                reply.FromCache = true;
                await SendAudioAsync(reply, cached);
                reply.Cts.Token.ThrowIfCancellationRequested();
                reply.Result = new SpeakResult(0, 0, 0, keep.Length, cached.Length, 0);
                _logger.LogInformation("TTS [{Tag}] {Kind} line played from the cache ({Seconds:0.0} s): no request to the voice", _tag, reply.Kind, AudioFormat.Phone.SecondsOf(cached.Length));
            }
            else
            {
                var sentences = Tracked(reply.FixedText is { } text ? Single(text) : _brain.RespondAsync(reply.Brain!), reply);
                var heard = keep is null ? null : new List<byte[]>();
                reply.Result = await _aura.SpeakAsync(sentences, audio =>
                {
                    heard?.Add(audio);
                    return SendAudioAsync(reply, audio);
                }, reply.Cts.Token);
                if (heard is not null && !reply.Cts.IsCancellationRequested)
                    _speechCache!.Put(_aura.Voice, keep!, heard.SelectMany(a => a).ToArray());   // spoken in full: the next call plays it at once
            }
            if (reply.Brain is { } brainReply)
                reply.ReplyText = brainReply.Text;
            if (reply.AudioStarted)
            {
                reply.MarkName = $"r{reply.Gen}";
                await SendToTwilioAsync(MediaStreamProtocol.Mark(_start.StreamSid, reply.MarkName));
            }
        }
        catch (OperationCanceledException) when (reply.Cts.IsCancellationRequested)
        {
            reply.Cancelled = true;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        Post(new ReplyFinished(reply, error));
    }

    // The same sentences, each also kept in the reply as it goes to the voice: what a reply that is cut off had said (or begun to say)
    private static async IAsyncEnumerable<string> Tracked(IAsyncEnumerable<string> sentences, Reply reply, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var sentence in sentences.WithCancellation(ct))
        {
            reply.SentText = reply.SentText.Length == 0 ? sentence.Trim() : reply.SentText + " " + sentence.Trim();
            yield return sentence;
        }
    }

    // A reply that was stopped after some of its audio went out (a key press, or the call ending): its words go into the transcript with a note saying
    // it was cut off, so nothing reads it as heard. Its text is what was handed to the voice, which may be more than the caller heard. The brain's
    // conversation is not changed: the model is not told about it, as before.
    private void RecordCutOff(Reply reply, string why)
    {
        if (!reply.AudioStarted)
            return;   // nothing of it reached the caller
        var text = (reply.FixedText ?? reply.SentText).Trim();
        if (text.Length == 0)
            return;
        _brain.ReplyCutOff();
        _logger.LogInformation("CALL [{Tag}] reply #{Gen} ({Kind}) was cut off: {Why}", _tag, reply.Gen, reply.Kind, why);
        _trace.Say(SpokenAt(reply), "agent", text, $"cut off: {why}; this is what was sent to the voice, not all of it was heard", reply.Gen);
    }

    private static async IAsyncEnumerable<string> Single(string text)
    {
        yield return text;
        await Task.CompletedTask;
    }

    // Aura's audio -> Twilio, in small frames (Twilio queues and plays them in order at real speed)
    private async ValueTask SendAudioAsync(Reply reply, byte[] audio)
    {
        if (!reply.AudioStarted && Volatile.Read(ref _playbackEndsAt) <= Now && MissingLeadIn(audio) is > 0 and var quiet)
            audio = [.. AudioFormat.Phone.Silence(quiet), .. audio];
        var chunk = Math.Max(1, AudioFormat.Phone.BytesFor(_options.OutChunkMs));
        for (var offset = 0; offset < audio.Length; offset += chunk)
        {
            if (reply.Cts.IsCancellationRequested)
                return;   // stopped (a key press): not one more frame after Twilio was told to drop what it had queued
            var length = Math.Min(chunk, audio.Length - offset);
            if (!reply.AudioStarted)
            {
                reply.FirstAudioSentAt = Now;
                reply.AudioStarted = true;
                _trace.Reach(CallCheckpoints.FirstAudio, $"{Now} ms after the call started ({reply.Kind})");
            }

            await SendToTwilioAsync(MediaStreamProtocol.Media(_start.StreamSid, audio.AsSpan(offset, length)));
            Interlocked.Increment(ref _framesOut);
            Interlocked.Add(ref _bytesOut, length);

            // when this audio will have finished playing: after what is already queued
            var startsAt = Math.Max(Volatile.Read(ref _playbackEndsAt), Now);
            var ends = startsAt + (long)Math.Round(AudioFormat.Phone.SecondsOf(length) * 1000);
            Volatile.Write(ref _playbackEndsAt, ends);
            _recorder?.AddAgent(audio.AsSpan(offset, length), startsAt);
        }
    }

    // How many bytes of quiet are missing before the first word of this audio: Agent:LeadInMs less the quiet it starts with
    private int MissingLeadIn(byte[] audio)
    {
        const int Quiet = 400;   // of 32767: the voice's breath and line noise are below it
        var loud = Array.FindIndex(audio, sample => Math.Abs((int)MuLaw.Decode(sample)) > Quiet);
        return AudioFormat.Phone.BytesFor(_options.LeadInMs) - (loud < 0 ? audio.Length : loud);
    }

    private void OnReplyFinished(Reply reply, Exception? error)
    {
        reply.Done = true;
        reply.Cts.Dispose();
        RecordTurn(reply, error);   // a reply that was replaced or stopped also cost model requests: it is a row too
        if (reply.Cancelled && error is null)
            RecordCutOff(reply, reply.InterruptedBy switch { KeyPress => "the caller pressed a key", CallerSpeech => "the caller spoke over it", _ => "it was stopped" });   // also one the answer has replaced already
        if (!ReferenceEquals(reply, _reply))
        {
            _logger.LogDebug("REPLY [{Tag}] #{Gen} finished after it was replaced ({Kind})", _tag, reply.Gen, reply.Kind);
            return;
        }

        _lastActivityAt = Math.Max(Now, Volatile.Read(ref _playbackEndsAt));
        if (error is not null)
        {
            OnReplyFailed(reply, error);
            return;
        }
        if (reply.Cancelled)
            return;

        // A spoken apology does not count as success: if GPT keeps failing the call must end, not apologise forever
        if (reply.Kind != ReplyKind.Fallback)
            _failures = 0;
        switch (reply.Kind)
        {
            case ReplyKind.Greeting:
                _brain.AddAgentLine(reply.FixedText!);
                if (_personalGreeting)
                    _logger.LogInformation("CALL [{Tag}] greeting spoken (it names the caller, so its text is not logged)", _tag);
                else
                    _logger.LogInformation("CALL [{Tag}] greeting spoken: \"{Text}\"", _tag, reply.FixedText);
                _trace.Say(SpokenAt(reply), "agent", reply.FixedText!, "greeting", reply.Gen);
                break;

            case ReplyKind.Llm when reply.ReplyText.Length > 0:
                _brain.CommitReply(reply.ReplyText);
                _logger.LogInformation("BRAIN [{Tag}] turn={Turn} heard=\"{Heard}\" reply=\"{Reply}\" ({Rounds} round(s), {Tools} tool call(s), {Guarded} sentence(s) replaced by the guard)",
                    _tag, _turnCount, _brain.LastCallerText, reply.ReplyText, reply.Brain?.Rounds, reply.Brain?.Tools.Count, reply.Brain?.Guarded.Count);
                LogTiming(reply);
                _replyCount++;
                _credit.Clear();   // the model answered, so the account has credit again
                RecordBrainReply(reply);
                _trace.Say(SpokenAt(reply), "agent", reply.ReplyText, turn: reply.Gen);
                _trace.Reach(CallCheckpoints.FirstReply, reply.FirstAudioSentAt is { } sent ? $"first audio {sent - reply.EotAt} ms after the caller stopped speaking" : "no audio");
                // GPT ended the call (end_call): hang up once its goodbye has played
                if (_brain.EndRequested)
                    EndAfterPlayback("the agent ended the call");
                break;

            case ReplyKind.Llm:
                _logger.LogWarning("BRAIN [{Tag}] turn={Turn} GPT returned no text, so nothing was said", _tag, _turnCount);
                RecordBrainReply(reply);
                if (_brain.EndRequested)
                    EndAfterPlayback("the agent ended the call");
                break;

            case ReplyKind.Goodbye:
                _trace.Say(SpokenAt(reply), "agent", reply.FixedText!, $"goodbye: {reply.EndReason}", reply.Gen);
                EndAfterPlayback(reply.EndReason ?? "goodbye");
                break;

            case ReplyKind.Fallback:
                _trace.Say(SpokenAt(reply), "agent", reply.FixedText!, "apology after a failed reply", reply.Gen);
                break;

            case ReplyKind.Menu:
                _brain.AddAgentLine(reply.FixedText!);
                _logger.LogInformation("KEYPAD [{Tag}] menu line spoken: \"{Text}\"", _tag, reply.FixedText);
                _trace.Say(SpokenAt(reply), "agent", reply.FixedText!, reply.Trigger == "silence" ? "asked whether the caller is there" : "keypad menu", reply.Gen);
                break;
        }

        // the call's record, as it stands now (the file is rewritten after every reply)
        _trace.Counters(Counts());
        _trace.Collected(_brain.State());
        _trace.Save();
    }

    private long MsOf(long timestamp) => (long)((timestamp - _clockStartTs) * 1000.0 / Stopwatch.Frequency);

    // The reply as a row of the call's history with its steps. All times are milliseconds from the start of the stream; the turn's own are counted from the end of the caller's turn.
    private void RecordTurn(Reply reply, Exception? error)
    {
        var brain = reply.Brain;
        var steps = new List<StepLogEntry> { new(reply.Gen, "end_of_turn", reply.EotAt, 0, reply.Trigger) };
        foreach (var step in brain?.Steps ?? [])
            steps.Add(new StepLogEntry(reply.Gen, step.Name, MsOf(step.StartTimestamp), step.DurationMs, step.Detail, step.FirstTextMs, step.PromptTokens, step.CachedTokens, step.CompletionTokens, step.Rows, step.Model));
        if (reply.FirstTokenAt is { } text)
            steps.Add(new StepLogEntry(reply.Gen, "first_text", text, 0));
        if (reply.FirstSentenceAt is { } sentence)
            steps.Add(new StepLogEntry(reply.Gen, "first_sentence", sentence, 0));
        if (reply.FirstAudioSentAt is { } audio)
            steps.Add(new StepLogEntry(reply.Gen, "first_audio", audio, 0));

        long? Since(long? at) => at.HasValue ? at.Value - reply.EotAt : null;
        var result = reply.Result;
        _trace.TurnLogged(new TurnLogEntry
        {
            Turn = reply.Gen, Trigger = reply.Trigger, ReplyKind = reply.Kind.ToString(),
            Outcome = error is not null ? "failed" : reply.Interrupted ? "interrupted" : reply.Cancelled ? "cancelled" : "spoken",
            StartedAtMs = reply.EotAt, SttConfidence = reply.Confidence is { } c ? Math.Round(c, 2) : null, CallerChars = reply.CallerChars, Interrupted = reply.Interrupted,
            Rounds = brain?.Rounds ?? 0, ToolCalls = brain?.Tools.Count ?? 0, Lookups = brain?.Tools.Count(t => t.Name == "lookup") ?? 0, Guarded = brain?.Guarded.Count ?? 0,
            FirstTextMs = Since(reply.FirstTokenAt), FirstSentenceMs = Since(reply.FirstSentenceAt), FirstAudioMs = Since(reply.FirstAudioSentAt),
            SpokenChars = CallHistoryRow.VoiceChars(reply.FromCache, result?.Chars, reply.SentText), SpeechSeconds = result is null ? 0 : Math.Round(AudioFormat.Phone.SecondsOf(result.AudioBytes), 1),
            Failure = error is null ? null : (error.Message.Length <= 300 ? error.Message : error.Message[..300]),
        }, steps);
        _loggedTurns.Add(reply.Gen);
        if (_playedEarly.Remove(reply.Gen, out var heardAt))
            _trace.Played(reply.Gen, heardAt);
    }

    // When the agent's words reached Twilio (the first audio), not when the reply was finished: the transcript lines up
    // with the recording
    private long SpokenAt(Reply reply) => reply.FirstAudioSentAt ?? Now;

    // What the brain did in this reply: tools called, sentences the guard replaced
    private void RecordBrainReply(Reply reply)
    {
        foreach (var tool in reply.Brain?.Tools ?? [])
            _trace.Tool(reply.EotAt, tool);
        foreach (var sentence in reply.Brain?.Guarded ?? [])
            _trace.Guarded(reply.EotAt, sentence);
    }

    // Ends the call once the audio already sent has played (plus a moment), so the last words are not cut off
    private void EndAfterPlayback(string why)
    {
        _goodbyeStarted = true;   // nothing more is taken from the caller
        var wait = (int)Math.Max(0, Volatile.Read(ref _playbackEndsAt) - Now) + 300;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(wait, _ct);
                Post(new EndNow(why));
            }
            catch (OperationCanceledException) { /* call over */ }
        });
    }

    private void OnReplyFailed(Reply reply, Exception error)
    {
        _failures++;
        _logger.LogWarning("REPLY [{Tag}] #{Gen} ({Kind}) failed: {Error}", _tag, reply.Gen, reply.Kind, error.Message);
        if (reply.Kind == ReplyKind.Llm)
            RecordBrainReply(reply);   // tools that ran before the failure still happened
        if (reply.Kind != ReplyKind.Menu)   // a menu line that failed is told to the caller like any failed reply; it is not one of the call's checkpoints
            _trace.Fail(reply.Kind switch
            {
                ReplyKind.Greeting => CallCheckpoints.FirstAudio,
                ReplyKind.Llm => CallCheckpoints.FirstReply,
                _ => CallCheckpoints.Ended,
            }, $"{reply.Kind} reply failed: {error.Message}");
        _trace.Counters(Counts());
        _trace.Save();

        if (error is VoiceServiceException { OutOfCredit: true } outOfCredit)
        {
            if (reply.Kind is ReplyKind.Llm or ReplyKind.Menu or ReplyKind.Fallback && !_goodbyeStarted)
            {
                DeclineForCredit(outOfCredit);
                return;
            }
            _credit.MarkOut(outOfCredit.Service, _options.OutOfCreditHoldMs);   // the voice itself, or the caller was already told: only the flag is left to set
        }

        if (reply.Kind == ReplyKind.Goodbye)
            End(reply.EndReason ?? "goodbye");
        else if (reply.Kind is ReplyKind.Greeting or ReplyKind.Fallback || _failures > _options.MaxReplyFailures)
            End($"replies keep failing: {error.Message}");
        else
            StartReply(ReplyKind.Fallback, _brain.FallbackText);   // tell the caller, then carry on listening
    }

    // A service said its credit is used up: the caller hears a polite decline and the call ends, and the calls that come next are declined at the door
    // (TwilioController) until OutOfCreditHoldMs has passed. If the voice is the one that is out, the decline cannot be spoken and the call just ends.
    private void DeclineForCredit(VoiceServiceException error)
    {
        _credit.MarkOut(error.Service, _options.OutOfCreditHoldMs);
        _logger.LogError("CALL [{Tag}] {Service} is out of credit ({Reason}): the caller is told politely and the call ends; new calls are declined for {Seconds} s",
            _tag, error.Service, error.Reason, _options.OutOfCreditHoldMs / 1000);
        if (_goodbyeStarted)
            return;
        _goodbyeStarted = true;   // nothing more is taken from the caller
        if (_reply is { Done: false })
            _reply.Cts.Cancel();
        StartReply(ReplyKind.Goodbye, Policy.Policy.Current.Text("unavailable"), $"{error.Service} {IVRAgent.Application.Dashboard.CallEndReasons.OutOfCredit}");
    }

    // The numbers to tune the speed from: how long after the caller stopped talking the first audio left
    private void LogTiming(Reply reply)
    {
        long? Since(long? at) => at.HasValue ? at.Value - reply.EotAt : null;
        var result = reply.Result;
        long? auraLag = result?.FirstAudioMs is { } firstAudio && result.FirstTextSentMs is { } firstText ? firstAudio - firstText : null;
        _logger.LogInformation(
            "TURN_TIMING [{Tag}] turn={Turn} end of turn -> GPT first text {Token} ms -> first sentence {Sentence} ms -> first audio sent to Twilio {Audio} ms | Aura first audio {AuraFirst} ms after its first text | {Seconds:0.0} s of speech, {Chars} characters",
            _tag, _turnCount, Since(reply.FirstTokenAt), Since(reply.FirstSentenceAt), Since(reply.FirstAudioSentAt),
            auraLag, result is null ? 0 : AudioFormat.Phone.SecondsOf(result.AudioBytes), result?.Chars ?? 0);
        _trace.Timing(new TimingLine(_turnCount, Since(reply.FirstTokenAt), Since(reply.FirstSentenceAt), Since(reply.FirstAudioSentAt), auraLag,
            Math.Round(result is null ? 0 : AudioFormat.Phone.SecondsOf(result.AudioBytes), 1), result?.Chars ?? 0));
    }

    // ── time: idle caller and the call's length limit ─────────────────────────

    private async Task TickLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));   // fine enough for a menu key to act promptly
            while (await timer.WaitForNextTickAsync(ct))
                Post(new Tick());
        }
        catch (OperationCanceledException)
        {
            // call over
        }
    }

    private void OnTick()
    {
        if (_keypad.Poll(Now, _brain.Menu is null ? null : _options.KeypadMenuPauseMs) is { } waited)   // an entry that waited for one more key
            OnEntry(waited);
        if (_goodbyeStarted)
            return;

        if (Now > _options.MaxCallMs)
        {
            SayGoodbye($"the call reached its time limit of {_options.MaxCallMs / 1000} s");
            return;
        }

        var busy = _reply is { Done: false } || Now < Volatile.Read(ref _playbackEndsAt) + _options.EchoTailMs;
        if (busy)
            return;
        var quiet = Now - _lastActivityAt;
        if (_options.StillThereMs > 0 && quiet > _options.StillThereMs)
        {
            if (_stillThereAsks >= 2)
            {
                SayGoodbye($"the caller was silent for {quiet / 1000} s after being asked twice", _options.SilentGoodbyeLine);
                return;
            }
            _lastActivityAt = Now;
            _logger.LogInformation("CALL [{Tag}] the caller has been quiet for {Seconds} s: asking whether they are there", _tag, quiet / 1000);
            StartReply(ReplyKind.Menu, _stillThereAsks++ == 0 ? _options.StillThereLine : _options.StillThereAgainLine, trigger: "silence");
        }
        else if (quiet > _options.IdleHangupMs)
            SayGoodbye($"the caller was silent for {quiet / 1000} s");
    }

    private void SayGoodbye(string reason, string? line = null)
    {
        _goodbyeStarted = true;
        _logger.LogInformation("CALL [{Tag}] saying goodbye: {Reason}", _tag, reason);
        if (_reply is { Done: false })      // a finished reply's token source is already disposed
            _reply.Cts.Cancel();
        StartReply(ReplyKind.Goodbye, line ?? _brain.Goodbye, reason);
    }
}
