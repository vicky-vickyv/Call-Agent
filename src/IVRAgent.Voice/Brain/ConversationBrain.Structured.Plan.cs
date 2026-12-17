using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// Who speaks once the model's values are in: the system's own words (a closing, a read-back, a message passed on) or the model's, and the
// closing after a booking. Part of the structured reply mode (ConversationBrain.Structured.cs).
public sealed partial class ConversationBrain
{
    // Everything GPT's fields ask for except the words, done in a fixed order. Returns the words the SYSTEM says (unscreened)
    // and decides whether GPT's own words are spoken (turn.SuppressSay).
    private List<string> Plan(Turn turn, BrainReply reply, SpeechState state)
    {
        turn.Planned = true;
        var system = new List<string>();

        bool collects;
        lock (_gate)
            collects = _flow.Fields.Count > 0;

        // A hand-off comes FIRST and alone: it swaps the flow, so reading back or closing the old flow's request in the same
        // reply would be nonsense (seen live: a read-back, a hand-off and a message in one reply). GPT asking to submit and to
        // hand off at once is confused: the submit wins and the hand-off is not made.
        if (turn.HandOffTarget is { } target && !turn.SubmitRequested)
        {
            FlowMenu? menu;
            lock (_gate)
                menu = _flow.Menu;   // of the flow being left
            var handOff = HandOff(target);
            _logger.LogInformation("TOOL [{Tag}] {Log}", _tag, handOff.LogLine);
            reply.Tools.Add(new ToolTrace("hand_off", BrainTools.Json(new { to = target }), handOff.ResultJson, handOff.LogLine));
            turn.HandOffResult = JsonNode.Parse(handOff.ResultJson);
            turn.SuppressSay = true;   // the other flow speaks next (in the second request)

            // a menu choice that was said, into a flow that waits behind its typed answer: the key's own line, and no second request
            if (handOff.Ok && SpokenChoiceLine(menu, target) is { } choice)
            {
                _logger.LogInformation("BRAIN [{Tag}] the menu choice was said: the key's own line is the reply (no second request)", _tag);
                system.AddRange(SentencesOf(choice));
                turn.HandOffComplete = true;
                return system;
            }

            // The flow's own hand-off line is said NOW, by the system, while the second request is already on its way: the caller
            // hears the answer as soon as the hand-off is known instead of after a whole second round (about 1.5 s).
            if (handOff.Ok && turn.HandOffResult is JsonObject result && result["say"]?.GetValue<string>() is { Length: > 0 } line)
            {
                system.AddRange(SentencesOf(line));
                result.Remove("say");
                result["already_said_to_the_caller"] = line;
                result["instruction"] = Policy.Policy.Current.Text("handOffInstructionSaid");
                turn.HandOffLineSpoken = true;
            }
            return system;
        }

        // A lookup: the caller hears "let me check" at once, GPT's own words are dropped (they would be said before it knows the answer)
        // and GPT is asked again with the result. A request being submitted wins.
        // A lookup that lacks only what the caller has yet to say (the passcode) is not announced and does not drop the model's words: the words it
        // wrote with the lookup ask for the missing thing, and are spoken (seen live: a second request made the caller wait 1.5 s for the same sentence).
        // When it wrote none, the lookup is answered as any other and the model asked again (below).
        if (turn.LookupTask is not null && !turn.SubmitRequested && !turn.LookupAsksCaller)
        {
            turn.LookupActive = true;
            turn.SuppressSay = true;
            // "let me check" only when something is being checked: a lookup that cannot run (the caller has not said the passcode yet) is not announced
            // once in a reply, and, unless Agent:CheckingOncePerCall is false, once in the whole call: the caller knows by then that a pause means a lookup, and the same words before
            // every answer were the most repeated thing on the live calls
            if (turn.LookupRuns && !state.CheckingSaid && CheckingLine(state) is { } checking)
            {
                system.AddRange(SentencesOf(checking));
                state.CheckingSaid = true;
            }
            return system;
        }

        if (turn.SubmitRequested && collects)
        {
            ToolOutcome outcome;
            bool yes;
            lock (_gate)
            {
                yes = _tools.CallerSaidYes;   // the caller's own words, not the model's say-so (CallMemory.NoteCallerWords)
                outcome = _tools.SubmitRequest(callerConfirmed: yes);
            }
            Trace(reply, "submit_request", yes ? """{"caller_confirmed":true}""" : """{"caller_confirmed":false}""", outcome);
            turn.Submitted = outcome.Ok;
            bool readBackFixesIt;
            lock (_gate)
                readBackFixesIt = _tools.ReadBackIsDue && turn.Refused.Count == 0;   // refused only because they have not been read back yet
            if (!outcome.Ok && !readBackFixesIt)
                turn.SubmitRefusal = JsonNode.Parse(outcome.ResultJson);
        }

        // a flow that needs no read-back or yes is saved by the system as soon as every required detail is known
        if (!turn.Submitted && turn.Refused.Count == 0)
        {
            bool auto;
            lock (_gate)
                auto = _tools.AutoSubmitDue;
            if (auto)
            {
                ToolOutcome outcome;
                lock (_gate)
                    outcome = _tools.SubmitRequest(callerConfirmed: true);
                Trace(reply, "submit_request", "{}", outcome);
                turn.Submitted = outcome.Ok;
                if (!outcome.Ok)
                    turn.SubmitRefusal = JsonNode.Parse(outcome.ResultJson);
            }
        }

        // the model ends the call while the request has every detail but was never sent: once in a call the details are read back instead (HoldEndForUnsentRequest)
        if (turn.EndCall && !turn.Submitted && collects && turn.Refused.Count == 0)
        {
            bool held;
            lock (_gate)
                held = _tools.HoldEndForUnsentRequest();
            if (held)
            {
                turn.EndCall = false;
                system.AddRange(SentencesOf(Policy.Policy.Current.Text("endUnsent")));
                _logger.LogInformation("TOOL [{Tag}] end_call held: the request has every detail but was never sent, so it is read back first", _tag);
            }
        }

        if (turn.Submitted)
        {
            lock (_gate)
            {
                if (_tools.HasSlot)
                    turn.NeedsBooking = true;   // the row is written and the calendar asked first: only then is it known what the caller may be told
                else
                    system.AddRange(SentencesOf(_tools.ClosingSpeech()));
            }
            turn.SuppressSay = true;
        }
        else if (turn.Refused.Count == 0 && collects)   // a flow that collects nothing has nothing to read back (it read back ". Is that correct?")
        {
            string? summary;
            string speech = "";
            lock (_gate)
            {
                summary = _tools.BeginReadBack();
                if (summary is not null)
                    speech = _tools.ReadBackSpeech(summary);
            }
            if (summary is not null)
            {
                reply.Tools.Add(new ToolTrace("read_back", "{}", BrainTools.Json(new { ok = true, summary, read_by = "the system" }), "read_back ok (read to the caller by the system)"));
                _logger.LogInformation("TOOL [{Tag}] read_back ok (read to the caller by the system)", _tag);
                system.AddRange(SentencesOf(speech));
                turn.SuppressSay = true;
                state.ReadBackSaid = true;
            }
        }

        if (!turn.Submitted && turn.Message is { } message)
        {
            bool again;
            lock (_gate)
                again = state.MessageTaken || state.LookupAnswered || _tools.MessageAlreadyTaken(message);
            if (!_flow.TakesMessages)
            {
                // the flow takes no message (the field is not even offered): what the model wrote there is dropped, its "say" is spoken as it is
                _logger.LogInformation("TOOL [{Tag}] take_message ignored (the flow {Flow} takes no message)", _tag, _flow.Agent);
            }
            else if (again)
            {
                // seen live: GPT set "message" in every round and the caller heard "I've passed your message" three times; and after a
                // lookup that found nothing it left a message nobody asked for: after a lookup the caller must say yes first
                _logger.LogInformation("TOOL [{Tag}] take_message ignored ({Why})", _tag, state.LookupAnswered ? "a lookup was just answered: the caller has not asked for it" : "already passed on");
            }
            else
            {
                ToolOutcome outcome;
                lock (_gate)
                    outcome = _tools.TakeMessageText(message);
                Trace(reply, "take_message", BrainTools.Json(new { message }), outcome);
                if (outcome.Ok)
                {
                    state.MessageTaken = true;
                    string passedOn;
                    lock (_gate)
                    {
                        passedOn = _tools.MessageText("passedOn");
                        if (_flow.EndAfterMessage)
                            turn.EndCall = true;   // the line below is the goodbye
                    }
                    system.AddRange(SentencesOf(passedOn));
                    turn.SuppressSay = true;
                }
            }
        }

        // a refused request is never followed straight by the end of the call: the caller first hears what happened (8 Dec 2026: "I can't submit that again", then
        // the line went dead although the demo was booked)
        if (turn.EndCall && turn.SubmitRefusal is not null)
        {
            turn.EndCall = false;
            _logger.LogInformation("TOOL [{Tag}] end_call held: a request was refused in this reply, so the caller hears what happened first", _tag);
        }

        if (turn.EndCall)
        {
            ToolOutcome outcome;
            lock (_gate)
                outcome = _tools.EndCallNow("the model ended the call");
            Trace(reply, "end_call", "{}", outcome);
        }

        // a refused detail or request: GPT's words would be about something that did not happen
        if (turn.Refused.Count > 0 || turn.SubmitRefusal is not null)
            turn.SuppressSay = true;
        return system;
    }

    // The request carries a time the application checked: the row is written, the calendar is asked NOW (the caller waits, a few seconds at most), and the caller is told it is scheduled
    // only if the calendar said so. Otherwise the flow's ordinary closing is said (the request is in, the team confirms the time) and the background sync goes on trying.
    private async Task<(List<string> Sentences, bool Trusted)> ClosingAfterBookingAsync(BrainReply reply, CancellationToken ct)
    {
        BrainTools tools;
        lock (_gate)
            tools = _tools;
        var watch = Stopwatch.StartNew();
        var scheduled = await tools.BookSavedAsync(ct);
        var log = scheduled ? $"book_meeting: the meeting is on the calendar ({watch.ElapsedMilliseconds} ms)" : $"book_meeting: not on the calendar yet ({watch.ElapsedMilliseconds} ms): the caller is told it is a request";
        Trace(reply, "book_meeting", "{}", new ToolOutcome(BrainTools.Json(new { scheduled }), log, false, scheduled));

        string closing;
        var trusted = false;
        lock (_gate)
        {
            var line = scheduled ? tools.ScheduledSpeech() : "";
            trusted = line.Length > 0;
            closing = trusted ? line : tools.ClosingSpeech();
        }
        return (SentencesOf(closing), trusted);
    }

    // The caller's last words are a farewell (the policy's patterns) and what the model said is no question: the call is over
    private bool CallerIsLeaving(string saidThisRound)
    {
        string words;
        lock (_gate)
        {
            if (_tools.EndRequested)
                return false;
            words = LatestCallerWords();
        }
        if (saidThisRound.Contains('?') || string.IsNullOrWhiteSpace(words) || KeypadText.IsTyped(words))
            return false;
        foreach (var pattern in Policy.Policy.Current.Guard.CallerFarewell)
            try
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(words, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    return true;
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                // a pattern that cannot be evaluated in time does not end a call
            }
        return false;
    }
}
