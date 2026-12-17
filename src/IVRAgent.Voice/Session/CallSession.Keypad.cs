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

// The keypad: keys pressed, collected into entries, menu keys (a flow, a line, a transfer to a person) and typed entries,
// and stopping the agent. Part of CallSession (CallSession.cs).
public sealed partial class CallSession
{
    // ── the keypad ────────────────────────────────────────────────────────────

    // A key press. The keys themselves are never logged (they may be a passcode): only that one came.
    private void OnKey(string key)
    {
        if (!KeypadInput.IsKey(key))
        {
            _logger.LogInformation("KEYPAD [{Tag}] a key this keypad does not have was ignored", _tag);
            return;
        }
        // keys are listened to only where the flow asks for them (its menu, a passcode, a phone number): anywhere else a key does nothing at all
        if (_brain.KeysWanted() == KeypadUse.None)
        {
            _logger.LogInformation("KEYPAD [{Tag}] a key was ignored: nothing in this part of the call takes keys", _tag);
            return;
        }
        _lastActivityAt = Now;
        _stillThereAsks = 0;
        _speculative?.Cancel("a key was pressed");   // an early answer was made for words that are no longer the whole turn
        var entry = _keypad.Press(key, Now);
        _logger.LogInformation("KEYPAD [{Tag}] a key was pressed ({Waiting} in this entry, {Total} in the call)", _tag, _keypad.Waiting, _keypad.Pressed);
        if (entry is not null)
            OnEntry(entry);
    }

    // A finished entry, by what keys are for right now:
    //   the menu       a LONE key (no #) is a menu key; several keys are nothing (ignored)
    //   a passcode     only an entry of exactly Agent:PasscodeLength digits is checked; any other costs no try and the caller is asked for the full passcode
    //   a phone number the digits are the caller's words (typed text)
    //   nothing        ignored
    private void OnEntry(KeypadEntry entry)
    {
        switch (_brain.KeysWanted())
        {
            case KeypadUse.Menu when _brain.Menu is { } menu:
                if (!entry.EndedWithHash && entry.Keys.Length == 1)
                    OnMenuKey(entry.Keys, menu);
                else
                    IgnoreEntry(KeypadText.Masked(KeypadText.Words(entry.Keys)), "several keys are not a menu key");
                break;
            case KeypadUse.Passcode:
                if (entry.Keys.Length == _options.PasscodeLength && entry.Keys.All(char.IsAsciiDigit))
                    OnTypedEntry(entry.Keys);
                else
                    OnIncomplete(entry.Keys, Policy.Policy.Current.Text("keypadPasscodeLength", ("length", _options.PasscodeLength.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                        $"not a passcode of {_options.PasscodeLength} digits (no try lost)");
                break;
            case KeypadUse.Number:
                if (entry.Keys.Count(char.IsAsciiDigit) is >= 7 and <= 15)
                    OnTypedEntry(entry.Keys);
                else
                    OnIncomplete(entry.Keys, Policy.Policy.Current.Text("keypadNumberLength"), "not a whole phone number");
                break;
            default:
                IgnoreEntry(KeypadText.Masked(KeypadText.Words(entry.Keys)), "nothing in this part of the call takes keys");
                break;
        }
    }

    // A passcode was expected and the entry is not one (too short or too long: a stray key, or a slow typist cut by the pause). It is not checked, so it costs
    // no try: the system asks for the full passcode, with no request to the model.
    private void OnIncomplete(string entry, string line, string why)
    {
        _turnCount++;
        _lastActivityAt = Now;
        var masked = KeypadText.Masked(KeypadText.Words(entry));
        _logger.LogInformation("KEYPAD [{Tag}] #{Turn} typed {Count} key(s), {Why}: not taken", _tag, _turnCount, entry.Length, why);
        if (_goodbyeStarted)
        {
            IgnoreEntry(masked, "the call is ending");
            return;
        }
        var active = _reply is { Done: false } ? _reply : null;
        var speaking = active is not null || Now < Volatile.Read(ref _playbackEndsAt);
        if (speaking)
        {
            if (!_options.KeypadInterrupts)
            {
                IgnoreEntry(masked, "the agent is speaking");
                return;
            }
            Interrupt(active);
        }
        _trace.Say(Now, "caller", masked, $"typed on the keypad, {why}");
        StartReply(ReplyKind.Menu, line);
    }

    // A key of the flow's menu. Menu keys are not secret, so they are logged as they are. Like typed text, a menu key stops the agent when it speaks.
    private void OnMenuKey(string key, FlowMenu menu, bool waited = false)
    {
        // The key's line depends on whether the number is on file (sayKnown): pressed while that is still being looked up (a slow database, a retry),
        // it is answered when the lookup ends, or after Agent:ReplyRecognitionWaitMs with what is known by then
        if (!waited && !_goodbyeStarted && !_brain.RecognitionOver && menu.Options.FirstOrDefault(o => o.Key == key) is { SayKnown.Length: > 0 })
        {
            _logger.LogInformation("KEYPAD [{Tag}] pressed {Key} while the number is still being looked up: answered when that ends", _tag, key);
            _lastActivityAt = Now;
            var generation = _generation;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _brain.WaitForRecognitionAsync(TimeSpan.FromMilliseconds(_options.ReplyRecognitionWaitMs), _ct);
                    Post(new MenuKeyReady(key, menu, generation));
                }
                catch (OperationCanceledException)
                {
                    // the call is over
                }
            });
            return;
        }

        _turnCount++;
        _lastActivityAt = Now;
        var option = menu.Options.FirstOrDefault(o => o.Key == key);
        var what = key == menu.RepeatKey ? "the menu again" : option?.Label ?? "not on the menu";
        _logger.LogInformation("KEYPAD [{Tag}] #{Turn} pressed {Key}: {What}", _tag, _turnCount, key, what);

        if (_goodbyeStarted)
        {
            IgnoreEntry($"pressed {key}", "the call is ending");
            return;
        }
        var active = _reply is { Done: false } ? _reply : null;
        if (active is not null || Now < Volatile.Read(ref _playbackEndsAt))
        {
            if (!_options.KeypadInterrupts)
            {
                IgnoreEntry($"pressed {key}", "the agent is speaking");
                return;
            }
            Interrupt(active);
        }
        _trace.Say(Now, "caller", $"pressed {key}", $"menu: {what}");

        if (key == menu.RepeatKey)
        {
            StartReply(ReplyKind.Menu, _brain.MenuSay());
            return;
        }
        if (option is null)
        {
            var notOnMenu = string.IsNullOrWhiteSpace(menu.NotOnMenu) ? Policy.Policy.Current.Text("menuNotOnMenu") : menu.NotOnMenu.Trim();
            StartReply(ReplyKind.Menu, $"{notOnMenu} {_brain.MenuSay()}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(option.Transfer))
        {
            StartTransfer(option, menu);
            return;
        }
        if (!string.IsNullOrWhiteSpace(option.Flow))
        {
            var switched = _brain.SwitchFlow(option.Flow);
            _logger.LogInformation("KEYPAD [{Tag}] {Log}", _tag, switched.LogLine);
            if (!switched.Ok)
            {
                StartReply(ReplyKind.Fallback, _brain.FallbackText);   // the flow is not there any more (it was edited since it loaded)
                return;
            }
        }
        if (!string.IsNullOrWhiteSpace(option.Ask))
        {
            // taken as said: the model answers, as the NEW flow when there is one (its rules decide what is asked next)
            _brain.AddCallerTurn(option.Ask);
            StartReply(ReplyKind.Llm, trigger: "menu");
            return;
        }
        // a fixed line, and when the flow now in use collects details, its first question
        var line = $"{_brain.MenuLine(option)} {_brain.OpeningQuestion()}".Trim();
        StartReply(ReplyKind.Menu, line);
    }

    // A menu key that passes the caller to a person. The line is said, then the audio stream is closed and Twilio rings the person (TwilioController: after-stream).
    // Nobody to ring (no valid number, outside hours, nothing to leave a note with): the caller is told so and the callback flow takes their details instead.
    private void StartTransfer(FlowMenuOption option, FlowMenu menu)
    {
        var name = option.Transfer!.Trim();
        var target = _options.TransferFor(name);
        var label = target?.LabelOr(name) ?? name;
        var why = target is null ? $"the settings have no transfer \"{name}\""
            : target.NotReady
            ?? (!target.IsOpen(DateTimeOffset.UtcNow) ? "it is outside the hours someone is there" : null)
            ?? (_transfers is null ? "this call cannot be passed on" : null);

        if (why is null)
        {
            _transfers!.Put(_start.CallSid, new TransferNote(name, _start.Parameters.GetValueOrDefault("callerNumber"), _start.Parameters.GetValueOrDefault("calledNumber")));
            _trace.Transferred(name, label, Now);
            _logger.LogInformation("TRANSFER [{Tag}] the caller is passed to {Label}: the line is said, then the stream closes and Twilio rings {Ring} s", _tag, label, target!.RingSeconds);
            _goodbyeStarted = true;   // nothing more is taken from the caller
            StartReply(ReplyKind.Goodbye, option.Say!.Trim(), $"transferred to {label}", trigger: "menu key");   // not "timer": the caller chose it
            return;
        }

        _logger.LogWarning("TRANSFER [{Tag}] {Label} cannot be rung: {Why}. The caller is told, and the flow \"{Callback}\" takes their details", _tag, label, why, _options.CallbackFlow);
        var nobody = Policy.Policy.Current.Text("transferNobody");
        if (string.IsNullOrWhiteSpace(_options.CallbackFlow))
        {
            StartReply(ReplyKind.Menu, $"{nobody} {_brain.MenuSay()}");   // nothing takes details: the caller hears what else they can do
            return;
        }
        var switched = _brain.SwitchFlow(_options.CallbackFlow);
        if (!switched.Ok)
        {
            StartReply(ReplyKind.Fallback, _brain.FallbackText);
            return;
        }
        StartReply(ReplyKind.Menu, $"{nobody} {_brain.OpeningQuestion()}".Trim());
    }

    // A finished entry is the caller's turn: "[keypad] 1234" goes to the brain like their words would (a typed passcode is checked like a spoken one),
    // and the transcript and the log get it masked. A key is never an echo of the agent's own voice, so, unlike speech, it is not ignored while the
    // agent speaks: it stops the agent (Agent:KeypadInterrupts) and is answered at once.
    private void OnTypedEntry(string entry)
    {
        _turnCount++;
        _lastActivityAt = Now;
        var words = KeypadText.Words(entry);
        var masked = KeypadText.Masked(words);
        _logger.LogInformation("KEYPAD [{Tag}] #{Turn} typed {Count} key(s)", _tag, _turnCount, entry.Length);

        var active = _reply is { Done: false } ? _reply : null;
        if (_goodbyeStarted)
        {
            IgnoreEntry(masked, "the call is ending");
            return;
        }
        if (active is { Kind: ReplyKind.Llm, AudioStarted: false })
        {
            // as for speech: nothing was said yet, so the keys belong to the same turn
            _logger.LogInformation("KEYPAD [{Tag}] #{Turn} joined with the previous words (no reply audio had started)", _tag, _turnCount);
            _trace.Say(Now, "caller", masked, "typed on the keypad, joined with the previous words");
            active.Cts.Cancel();
            _brain.AmendLastCallerTurn(words);
            StartReply(ReplyKind.Llm, trigger: "keys", callerChars: entry.Length);
            return;
        }

        var speaking = active is not null || Now < Volatile.Read(ref _playbackEndsAt);
        if (speaking)
        {
            if (!_options.KeypadInterrupts)
            {
                IgnoreEntry(masked, "the agent is speaking");
                return;
            }
            Interrupt(active);
        }

        _trace.Say(Now, "caller", masked, speaking ? "typed on the keypad, the agent was stopped" : "typed on the keypad");
        _brain.AddCallerTurn(words);
        StartReply(ReplyKind.Llm, trigger: "keys", callerChars: entry.Length);
    }

    private void IgnoreEntry(string masked, string why)
    {
        _ignoredTurns++;
        _trace.Step(new StepLogEntry(_generation, "ignored", Now, 0, "keys: " + why));
        _logger.LogInformation("KEYPAD [{Tag}] #{Turn} ignored: {Why}", _tag, _turnCount, why);
        _trace.Say(Now, "caller", masked, $"typed on the keypad, ignored: {why}");
    }

    // Stops the agent: the reply is cancelled (it sends no more audio) and Twilio is told to drop what it had queued. The answer to the keys starts
    // at once, but its first audio is a GPT call away, long after the clear message has gone out. by: what stopped it, for the log and the record.
    private void Interrupt(Reply? active, string by = KeyPress)
    {
        _logger.LogInformation("{Kind} [{Tag}] the agent was stopped by {By} (reply #{Gen})", by == KeyPress ? "KEYPAD" : "BARGE-IN", _tag, by == KeyPress ? "the keys" : by, active?.Gen);
        if (active is not null)
        {
            active.Interrupted = true;
            active.InterruptedBy = by;
            active.Cts.Cancel();
        }
        Volatile.Write(ref _playbackEndsAt, Now);
        _recorder?.CutAgent(Now);   // what was queued after this moment never played: the recording leaves it out
        _ = Task.Run(async () =>
        {
            try
            {
                await SendToTwilioAsync(MediaStreamProtocol.Clear(_start.StreamSid));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "KEYPAD [{Tag}] Twilio could not be told to drop the audio it had queued", _tag);
            }
        });
    }
}
