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

// What the caller says, as Flux reports it: their turns, the early answer when Flux thinks a turn is over, turns that are ignored,
// and the barge-in (the caller's speech stopping the agent while it speaks). Part of CallSession (CallSession.cs).
public sealed partial class CallSession
{
    // ── Flux: what the caller said ────────────────────────────────────────────

    private async Task ReadTurnsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var turn in _flux.Turns.ReadAllAsync(ct))
                Post(new FromFlux(turn));
            if (!ct.IsCancellationRequested)
                Post(new FluxEnded(_flux.FailureReason ?? "Flux closed the connection"));
        }
        catch (OperationCanceledException)
        {
            // call over
        }
    }

    private void OnTurn(FluxTurnInfo turn)
    {
        if (turn.Event == FluxEvent.StartOfTurn)
        {
            _lastActivityAt = Now;
            _logger.LogDebug("TURN [{Tag}] caller started speaking at {Ms} ms", _tag, Now);
            if (turn.Transcript.Length > 0)
                TryBargeIn(turn.Transcript, turn.Confidence);   // the first words already: the earliest moment the agent can be stopped
            return;
        }
        if (turn.Event == FluxEvent.EagerEndOfTurn)
        {
            OnEagerEndOfTurn(turn);
            return;
        }
        if (turn.Event == FluxEvent.TurnResumed)
        {
            _lastActivityAt = Now;
            _speculative?.Cancel("the caller kept talking");
            return;
        }
        if (turn.Event != FluxEvent.EndOfTurn)
        {
            if (turn.Transcript.Length > 0)
            {
                _lastActivityAt = Now;
                if (turn.Event == FluxEvent.Update)
                    TryBargeIn(turn.Transcript, turn.Confidence);   // the caller is talking over the agent: their words so far may stop it at once
            }
            return;
        }

        var text = turn.Transcript.Trim();
        if (text.Length == 0)
            return;
        text = _speculative?.Resolve(text) ?? text;   // the words of the early answer, if they are the same words
        if (_brain.IsSaidSecret(text))
            text = KeypadText.SaidAloud;   // a passcode said aloud is not written to the log or the transcript
        var bargedIn = _bargedIn;   // this turn cut the agent off while it was still going on: it is answered
        _bargedIn = false;

        _turnCount++;
        _lastActivityAt = Now;
        _stillThereAsks = 0;   // they are there
        _logger.LogInformation("TURN [{Tag}] #{Turn} heard \"{Text}\" (confidence {Confidence})", _tag, _turnCount, text, turn.Confidence);
        _trace.Reach(CallCheckpoints.FirstTranscript, $"{Now} ms after the call started, confidence {turn.Confidence?.ToString("0.00") ?? "?"}");

        if (turn.Confidence is { } confidence && confidence < _options.MinConfidence)
        {
            _logger.LogWarning("TURN [{Tag}] #{Turn} ignored: Flux is only {Confidence} sure of the words (minimum {Min})",
                _tag, _turnCount, confidence, _options.MinConfidence);
            _trace.Say(Now, "caller", text, $"ignored: Flux was only {confidence:0.00} sure of the words");
            _speculative?.Cancel("the turn is not answered");
            return;
        }

        var active = _reply is { Done: false, Interrupted: false } ? _reply : null;   // a reply that was stopped is over, even before its task has finished
        var agentOnLine = active is not null || Now < Volatile.Read(ref _playbackEndsAt) + _options.EchoTailMs;
        if (_goodbyeStarted)
        {
            Ignore(text, "the call is ending");
        }
        else if (active is { Kind: ReplyKind.Llm, AudioStarted: false } && !Acted(active))
        {
            // GPT has not produced anything we could have said yet: take the new words as part of the same turn
            _logger.LogInformation("TURN [{Tag}] #{Turn} joined with the previous words (no reply audio had started)", _tag, _turnCount);
            _trace.Say(Now, "caller", text, "joined with the previous words (no reply audio had started)");
            _speculative?.Cancel("the words are joined with the previous ones");
            active.Cts.Cancel();
            _brain.AmendLastCallerTurn(text);
            StartReply(ReplyKind.Llm, trigger: "speech", callerChars: text.Length, confidence: turn.Confidence);
        }
        else if (agentOnLine && !bargedIn && !TryBargeIn(text, turn.Confidence))
        {
            var why = active is not null ? "the agent is speaking" : "the agent's audio is still playing on the line";
            var playing = active ?? _reply;
            if (_options.BargeIn.KeepWordsSaidOver && BargeIn.WorthKeeping(_options.BargeIn, text, playing is null ? null : (playing.FixedText ?? playing.SentText)))
            {
                _keptWords = (_keptWords + " " + text).Trim();
                why += "; kept for the next turn";
            }
            Ignore(text, why);
        }
        else
        {
            if (_keptWords.Length > 0)
            {
                _logger.LogInformation("TURN [{Tag}] #{Turn} the words said over the agent come first in this turn", _tag, _turnCount);
                text = $"{_keptWords} {text}";
                _keptWords = "";
            }
            _trace.Say(Now, "caller", text);
            _brain.AddCallerTurn(text);
            StartReply(ReplyKind.Llm, trigger: "speech", callerChars: text.Length, confidence: turn.Confidence);
        }
    }

    // A reply that already did something that cannot be undone (a request or a message saved) is never dropped by joining the caller's next words to its
    // turn: its own words (the confirmation) must be heard. Seen on the dev server, 8 Dec 2026: "Yeah." saved the demo, "book it." joined the turn, the reply
    // that said it was booked was dropped, and the new one only heard "already submitted".
    private static readonly HashSet<string> SavingTools = new(["submit_request", "take_message"], StringComparer.OrdinalIgnoreCase);

    private static bool Acted(Reply reply)
    {
        if (reply.Brain is not { } brain)
            return false;
        var done = brain.Tools.ToArray();   // the brain adds to the list on its own thread: a copy, never an enumeration of it
        return done.Any(t => SavingTools.Contains(t.Name) && !t.Result.Contains("\"saved\":false", StringComparison.Ordinal) && !t.Result.Contains("\"ok\":false", StringComparison.Ordinal));
    }

    // Flux thinks the caller has finished but is not sure yet: ask GPT now, for the case that they have
    private void OnEagerEndOfTurn(FluxTurnInfo turn)
    {
        var text = turn.Transcript.Trim();
        if (_speculative is null || text.Length == 0 || _goodbyeStarted || _brain.IsSaidSecret(text))
            return;
        if (turn.Confidence is { } confidence && confidence < _options.MinConfidence)
            return;
        var busy = !_bargedIn && (_reply is { Done: false, Interrupted: false } || Now < Volatile.Read(ref _playbackEndsAt) + _options.EchoTailMs);
        if (busy)
            return;   // the turn would be ignored (or joined): nothing to answer early. A turn that cut the agent off is answered: it may start early too

        if (_brain.UsesNewEngine)
        {
            if (_brain.PreviewEngine(text) is { } early)
                _speculative.Start(early.Messages, early.Tools, early.ForceTool, text);
            return;
        }
        var request = _brain.PreviewRequest(text);
        _speculative.Start(request.Messages, request.Tools, request.ForceTool, text);
    }

    // The words kept while the agent spoke (KeepWordsSaidOver), answered when its reply has been heard and the caller has said nothing more
    private string _keptWords = "";

    private void AnswerKeptWords(string mark)
    {
        if (_keptWords.Length == 0 || _goodbyeStarted || _reply is not { Done: true, Interrupted: false } heard || heard.MarkName != mark)
            return;
        var text = _keptWords;
        _keptWords = "";
        _turnCount++;
        _logger.LogInformation("TURN [{Tag}] #{Turn} the words said over the agent are answered now that it has finished", _tag, _turnCount);
        _trace.Say(Now, "caller", text, "said while the agent was speaking, answered when it had finished");
        _brain.AddCallerTurn(text);
        StartReply(ReplyKind.Llm, trigger: "speech", callerChars: text.Length);
    }

    private void Ignore(string text, string why)
    {
        _speculative?.Cancel("the turn is not answered");
        _ignoredTurns++;
        _trace.Step(new StepLogEntry(_generation, "ignored", Now, 0, why));
        _logger.LogInformation("TURN [{Tag}] #{Turn} ignored: {Why}", _tag, _turnCount, why);
        _trace.Say(Now, "caller", text, $"ignored: {why}");
    }

    private const string KeyPress = "a key press";
    private const string CallerSpeech = "the caller's speech";

    // The caller speaks while the agent's audio is playing: when the words pass the barge-in rules (BargeIn.cs), the agent is stopped as a key
    // would stop it, the model is given what it had already said (so it knows where it was cut), and the end of the caller's turn is answered.
    // True when it cut. Never during a goodbye or a transfer line, nor during the greeting unless Agent:BargeIn:DuringGreeting.
    private bool TryBargeIn(string words, double? confidence)
    {
        if (_goodbyeStarted || _bargedIn || _reply is not { AudioStarted: true, Interrupted: false } playing)
            return false;
        if (playing.Done && Now >= Volatile.Read(ref _playbackEndsAt))
            return false;   // its audio has finished playing: nothing to stop
        if (playing.Kind == ReplyKind.Goodbye || (playing.Kind == ReplyKind.Greeting && !_options.BargeIn.DuringGreeting))
            return false;

        var said = (playing.FixedText ?? playing.SentText).Trim();
        var speakingFor = Now - (playing.FirstAudioSentAt ?? Now);
        var verdict = BargeIn.Judge(_options.BargeIn, words, confidence, speakingFor, said);
        if (!verdict.Cut)
        {
            _logger.LogDebug("BARGE-IN [{Tag}] not cut: {Why}", _tag, verdict.Why);
            return false;
        }

        _logger.LogInformation("BARGE-IN [{Tag}] the caller spoke over reply #{Gen} ({Kind}): {Why}", _tag, playing.Gen, playing.Kind, verdict.Why);
        _speculative?.Cancel("the caller cut the agent off");
        _bargedIn = true;
        _lastActivityAt = Now;
        Interrupt(playing.Done ? null : playing, CallerSpeech);
        playing.Interrupted = true;   // also a reply whose audio had all gone out and was still playing
        playing.InterruptedBy = CallerSpeech;

        // The conversation keeps what the caller can have heard of the reply, by how long its audio had played (Agent:BargeIn:CharsPerSecond), so
        // the model never believes it said what it did not. A reply still being made was never added: its heard part is, now, before the caller's
        // turn, so the order is the order on the line. A reply that had finished is in it whole: it is cut back to what was heard.
        var whole = playing.Done ? (playing.FixedText ?? playing.ReplyText).Trim() : said;
        var heard = BargeIn.Heard(whole, speakingFor, _options.BargeIn.CharsPerSecond);
        if (!playing.Done)
        {
            if (heard.Length > 0 && playing.Kind == ReplyKind.Llm)
                _brain.CommitReply(heard, said.Length);
            else if (heard.Length > 0)
                _brain.AddAgentLine(heard);
        }
        else
            _brain.CutLastAgentLine(whole, heard);   // only when that line is the last one of the conversation (an apology never is in it)
        _trace.Step(new StepLogEntry(playing.Gen, "barge_in", Now, speakingFor, $"{verdict.Why}; heard about {heard.Length} of {whole.Length} characters"));
        return true;
    }
}
