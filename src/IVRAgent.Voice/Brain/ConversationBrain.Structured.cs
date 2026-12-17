using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// The "structured" reply mode (see StructuredReply.cs): ONE request to GPT per turn.
//
//   the caller's turn -> GPT must call reply({save, submit, hand_off, message, end_call, say})   (say is LAST)
//
// The fields arrive in that order and the code acts on each as soon as it is complete, so by the time the first word of
// "say" arrives the code already knows what happened:
//   save       every detail is checked (Grounding, kind, nothing after the request is saved) and stored
//   submit     the request is saved if every gate allows it (all details, the read-back, a caller turn after it ...)
//   then, when "say" starts, the code decides WHO SPEAKS:
//     the request was saved       -> the SYSTEM says the closing (the flow's own words)
//     the details are now complete or changed -> the SYSTEM reads them back (the flow's own words)
//     a message was left          -> the SYSTEM says it was passed on
//     a hand-off was made, or a detail was refused -> nobody yet: GPT is asked once more (below)
//     otherwise                   -> GPT's "say" is spoken, AS IT IS WRITTEN
//   GPT's own words are dropped whenever the system speaks, so the caller never hears the same thing twice and never
//   hears "thanks, I have your number" for a number the code refused.
//
// A second request is made only when GPT has something left to do: a refused save or submit (it must ask the caller), a
// hand-off (the new flow speaks), or it said nothing at all. Everything spoken, GPT's words and the system's, goes through
// the same claim guard.
public sealed partial class ConversationBrain
{
    private sealed class SpeechState
    {
        public readonly long StartedTs = System.Diagnostics.Stopwatch.GetTimestamp();
        public IReadOnlyList<decimal> CallerFigures = [];   // the figures the caller said in this turn: they may be said back (seen live: "seven pm" was replaced)
        public bool SlotRefused;   // the model has been told once in this reply that only check_slot sets the time: further tries in the same reply are ignored (it repeated them in every round and ran out of rounds)
        public bool FirstText;
        public bool FirstSentence;
        public int Sentences;
        public bool CheckingSaid;
        public bool ReadBackSaid;   // the system read the details back in this reply: it ends with "Is that correct?", nothing the model says after it is spoken   // "let me check that" was said once in this reply (not again for each round)
        public bool LookupAnswered; // a lookup's result was given to the model in this reply: leaving a message is then the caller's yes to ask for
        public int Lookups;         // lookups started in this reply
        public HashSet<string> LookupKeys = new(StringComparer.OrdinalIgnoreCase);   // the lookups already run in this reply (query + arguments) (a model that keeps asking is stopped)
        public bool MessageTaken;   // a message for the team was passed on in this reply (one is enough, however many rounds)
    }

    // What has happened in one request, built up as the reply streams in
    private sealed class Turn
    {
        public JsonArray Saved { get; } = new();
        public JsonArray Refused { get; } = new();
        public HashSet<string> Seen { get; } = new();    // top-level keys already acted on
        public bool SubmitRequested;
        public bool EndCall;
        public string? HandOffTarget;
        public string? Message;
        public bool Planned;
        public bool SuppressSay;
        public bool Submitted;
        public bool NeedsBooking;   // the request carries a checked time: the closing waits for the calendar (see ClosingAfterBookingAsync)
        public JsonNode? SubmitRefusal;
        public JsonNode? HandOffResult;
        public bool HandOffLineSpoken;
        public bool HandOffComplete;   // the system's line said everything: the model is not asked again
        public LookupRequest? Lookup;
        public Task<(string ResultJson, string LogLine)>? LookupTask;   // started the moment the model's "lookup" was complete, so it runs while it writes the rest
        public bool LookupActive;
        public bool HeldLookupIgnored;   // the model asked for rows already in its prompt: its own words are spoken, the lookup is not answered again
        public string? HeldResultJson;   // ... and those rows, handed back when the words only announced them (LeadIn)
        public bool LookupRuns;   // the lookup will really read the database; false when it is answered at once (it lacks what it needs, it is locked ...)
        public bool LookupAsksCaller;   // ... and it was not run only because the caller has not said what it needs yet
        public string LookupPlanLog = "";
        public JsonNode? LookupResult;
    }

    private const int MaxLookupsPerReply = 3;

    private async IAsyncEnumerable<string> RespondStructuredAsync(BrainReply reply, [EnumeratorCancellation] CancellationToken ct)
    {
        var spoken = new StringBuilder();
        var screen = new ReplyScreen();
        var state = new SpeechState();
        var roundMessages = new List<ChatMessage>();
        var finished = false;

        lock (_gate)
        {
            _logger.LogInformation("BRAIN [{Tag}] turn state ({Flow}): {State}", _tag, _flow.Agent, _memory.StateSummary(forLog: true));
            state.CallerFigures = CallerFigures();
        }

        // a typed passcode is checked, and answered when it verifies, by the system (ConversationBrain.Typed.cs)
        if (await TryTypedAnswerAsync(reply, ct) is { } typedOutcome)
        {
            state.LookupKeys.Add(typedOutcome.Key);   // asked again by the model: not run again
            state.LookupAnswered = true;
            if (typedOutcome.Line is { } typedLine)
            {
                foreach (var sentence in SentencesOf(typedLine))
                    if (Speak(sentence, reply, screen, state, spoken) is { } safe)
                        yield return safe;
                reply.Text = spoken.ToString().Trim();
                yield break;
            }
            roundMessages.AddRange(typedOutcome.Seed);
        }
        // a time picked from the ones just offered is checked by the system (ConversationBrain.Picked.cs)
        else if (await TryPickedSlotAsync(reply, ct) is { } picked)
        {
            state.LookupKeys.Add(picked.Key);
            state.LookupAnswered = true;
            roundMessages.AddRange(picked.Seed);
        }
        // any other "more": the model is reminded of its last answer, so it moves on instead of repeating it
        else if (MoreNote() is { } moreNote)
            roundMessages.Add(moreNote);

        var rounds = Math.Max(1, _options.MaxToolRounds);
        var menuAtStart = Volatile.Read(ref _menuSwitches);
        for (var round = 0; round < rounds; round++)
        {
            if (LeftByMenu(menuAtStart))
                yield break;
            // handed over to a demo or a call back the new engine takes: it gets the caller's own words, so a name or a time they said is not asked for again
            if (round > 0 && (UsesNewKey2 || UsesNewCallBack))
            {
                if (UsesNewKey2 && state.Sentences == 0 && Speak("Sure, let's set up a demo request.", reply, screen, state, spoken) is { } opening)
                    yield return opening;
                await foreach (var sentence in EngineAnswerAsync(reply, ct, arriving: true))
                    yield return sentence;
                reply.Text = $"{spoken.ToString().Trim()} {reply.Text}".Trim();
                yield break;
            }
            var roundSession = _active;
            reply.Rounds = round + 1;
            var turn = new Turn();
            var parser = new ReplyStreamParser();
            var chunker = new SentenceChunker(_options.SentenceMinChars);
            var arguments = new StringBuilder();
            ToolCall? call = null;
            var plainText = false;
            var spokenBeforeRound = state.Sentences;
            var charsBeforeRound = spoken.Length;

            IReadOnlyList<ToolDefinition> definitions;
            lock (_gate)
                definitions = _tools.ReplyDefinitions;

            var requestTs = Stopwatch.GetTimestamp();
            long firstTextMs = -1;
            ChatUsage? usage = null;
            var streamed = false;
            try
            {
            await foreach (var delta in (reply.Chat ?? _chat).StreamAsync(BuildMessages(roundMessages), definitions, _tag, ct, ReplyArgs.FunctionName))
            {
                if (firstTextMs < 0 && delta is TextDelta or ToolArgumentsDelta)
                    firstTextMs = (long)Stopwatch.GetElapsedTime(requestTs).TotalMilliseconds;
                List<ReplyPiece> pieces;
                switch (delta)
                {
                    case UsageDelta reported:
                        usage = reported.Usage;
                        continue;
                    case ToolArgumentsDelta { Name: ReplyArgs.FunctionName } fragment:
                        arguments.Append(fragment.Fragment);
                        pieces = parser.Feed(fragment.Fragment);
                        break;
                    case ToolCallsDelta calls:
                        call = calls.Calls.FirstOrDefault(c => c.Name == ReplyArgs.FunctionName);
                        continue;
                    case TextDelta text:
                        // GPT wrote words instead of calling reply: the words are the reply
                        pieces = plainText ? [new ReplyPiece(SayText: text.Text)] : [new ReplyPiece(SayStarted: true), new ReplyPiece(SayText: text.Text)];
                        plainText = true;
                        break;
                    default:
                        continue;
                }

                foreach (var piece in pieces)
                {
                    if (piece.Key is not null)
                    {
                        ApplyValue(turn, piece.Key, piece.Raw!, reply, state, ct);
                    }
                    else if (piece.SayStarted)
                    {
                        if (!turn.Planned)
                        {
                            foreach (var raw in Plan(turn, reply, state))
                                if (Speak(raw, reply, screen, state, spoken) is { } safe)
                                    yield return safe;
                            if (turn.NeedsBooking)
                            {
                                var (closing, trusted) = await ClosingAfterBookingAsync(reply, ct);
                                foreach (var raw in closing)
                                    if (Speak(raw, reply, screen, state, spoken, trusted: trusted) is { } safe)
                                        yield return safe;
                                turn.NeedsBooking = false;
                            }
                        }
                    }
                    else if (piece.SayText is { Length: > 0 } words && !turn.SuppressSay)
                    {
                        if (!state.FirstText)
                        {
                            state.FirstText = true;
                            reply.OnFirstText?.Invoke();
                        }
                        foreach (var sentence in chunker.Add(words))
                            if (Speak(sentence, reply, screen, state, spoken, modelWords: true) is { } safe)
                                yield return safe;
                    }
                }
            }
            streamed = true;
            }
            finally
            {
                AddRequestStep(reply, round, requestTs, firstTextMs, usage, streamed);
            }
            if (!turn.SuppressSay && chunker.Finish() is { } rest && Speak(rest, reply, screen, state, spoken, modelWords: true) is { } safeRest)
                yield return safeRest;

            // what the stream did not show piece by piece (the whole call arriving at once, an unusual order): act on it now
            var parsed = ReplyArgs.TryParse(call?.ArgumentsJson ?? arguments.ToString());
            if (parsed is null && arguments.Length > 0)
                _logger.LogWarning("BRAIN [{Tag}] the reply call could not be read ({Chars} characters): only what was already done counts", _tag, arguments.Length);
            if (parsed is not null)
            {
                if (!turn.Seen.Contains("save") && parsed.Save.Count > 0)
                    ApplySaves(turn, parsed.Save, reply, state);
                if (!turn.Seen.Contains("submit")) turn.SubmitRequested = parsed.Submit;
                if (!turn.Seen.Contains("hand_off")) turn.HandOffTarget = parsed.HandOff;
                if (!turn.Seen.Contains("lookup")) StartLookup(turn, parsed.Lookup, reply, state, ct);
                if (!turn.Seen.Contains("message")) turn.Message = parsed.Message;
                if (!turn.Seen.Contains("end_call")) turn.EndCall = parsed.EndCall;
            }
            if (!turn.Planned)
            {
                foreach (var raw in Plan(turn, reply, state))
                    if (Speak(raw, reply, screen, state, spoken) is { } safe)
                        yield return safe;
                if (turn.NeedsBooking)
                {
                    var (closing, trusted) = await ClosingAfterBookingAsync(reply, ct);
                    foreach (var raw in closing)
                        if (Speak(raw, reply, screen, state, spoken, trusted: trusted) is { } safe)
                            yield return safe;
                    turn.NeedsBooking = false;
                }
            }
            if (parsed is not null && !parser.SayFound && !plainText && !turn.SuppressSay && parsed.Say.Length > 0)
            {
                if (!state.FirstText)
                {
                    state.FirstText = true;
                    reply.OnFirstText?.Invoke();
                }
                foreach (var sentence in SentencesOf(parsed.Say))
                    if (Speak(sentence, reply, screen, state, spoken, modelWords: true) is { } safe)
                        yield return safe;
            }

            // a lookup that was asked for: the result is what GPT answers from next. One that only lacked what the caller has to say is not asked
            // again when the model's own words already asked for it.
            if (turn.LookupAsksCaller && turn.LookupTask is not null && state.Sentences > 0)
                _logger.LogInformation("TOOL [{Tag}] {Log}: the model's own words ask the caller, so they are spoken (no second request)", _tag, turn.LookupPlanLog);
            else if ((turn.LookupActive || turn.LookupAsksCaller) && turn.LookupTask is not null)
            {
                var (lookupJson, lookupLog) = await turn.LookupTask;
                _logger.LogInformation("TOOL [{Tag}] {Log}", _tag, lookupLog);
                reply.Tools.Add(new ToolTrace("lookup", BrainTools.Json(new { query = turn.Lookup!.Query, args = turn.Lookup.Args.Keys }), lookupJson, lookupLog));
                turn.LookupResult = JsonNode.Parse(lookupJson);
                lock (_gate)
                    roundSession.Tools.ApplyLookupEffects();   // a checked time is taken into the call's memory
                roundSession.Lookups.AddFacts(NumberGuard.FactsIn(lookupJson));   // the only figures the model may now say about the caller's data
                roundSession.Lookups.AddWords(NameWatch.WordsIn(lookupJson));
                state.LookupAnswered = true;
            }

            // the rows it asked for are already in its prompt, but its words only announced them ("Let me tell you about the categories."): they are handed back, so it says them
            if (turn.HeldLookupIgnored && turn.HeldResultJson is not null && !EndRequested && LeadIn.EndsWith(spoken.ToString(charsBeforeRound, spoken.Length - charsBeforeRound)))
            {
                _logger.LogInformation("TOOL [{Tag}] the model's words only announce the rows it asked for (they are in its prompt): the rows are handed back so it says them", _tag);
                turn.LookupResult = JsonNode.Parse(turn.HeldResultJson);
                turn.HeldLookupIgnored = false;
            }

            // ── does GPT have anything left to do? ───────────────────────────────────────────
            var instructions = new List<string>();
            if (turn.LookupResult is not null)
                instructions.Add(Policy.Policy.Current.Text("roundLookupResult"));
            if (turn.Refused.Count > 0)
                instructions.Add(Policy.Policy.Current.Text("roundRefused"));
            if (turn.SubmitRefusal is not null)
                // already saved is not a failure: the caller hears that it is done (8 Dec 2026: "I can't submit that again", then the call ended)
                instructions.Add(Policy.Policy.Current.Text(turn.SubmitRefusal["code"]?.ToString() == "already_submitted" ? "roundSubmitAlready" : "roundSubmitRefused"));
            if (turn.HandOffResult is not null && !turn.HandOffComplete)
                instructions.Add(Policy.Policy.Current.Text(turn.HandOffLineSpoken ? "roundHandOffSaid" : "roundHandOffNotSaid"));
            // The request is saved and its closing is said: nothing is left to ask the model, whatever else it sent with the yes (seen live on the first booked demo: it tried to save
            // the time again, was refused, asked for a time to check, and the call went on for twenty seconds after "Goodbye" instead of ending).
            if (turn.Submitted || state.ReadBackSaid)
                instructions.Clear();
            if ((state.Sentences == 0 || (turn.HeldLookupIgnored && state.Sentences == spokenBeforeRound)) && !EndRequested && turn.HandOffResult is null && instructions.Count == 0)
            {
                // GPT saved a detail and said nothing: the flow's own question for the next detail is faster than asking GPT again
                if (turn.Saved.Count > 0 && NextQuestion() is { } question)
                {
                    foreach (var sentence in SentencesOf(question))
                        if (Speak(sentence, reply, screen, state, spoken) is { } safe)
                            yield return safe;
                    _logger.LogInformation("BRAIN [{Tag}] GPT saved a detail and said nothing: the next question was asked from the flow (no second request)", _tag);
                }
                else
                    instructions.Add(Policy.Policy.Current.Text("roundSaidNothing"));
            }

            if (instructions.Count == 0)
            {
                // the caller said goodbye and the model answered but did not end the call: it ends after this reply (the model forgets end_call; the line stayed open until "Hello?")
                if (CallerIsLeaving(spoken.ToString(charsBeforeRound, spoken.Length - charsBeforeRound)))
                {
                    ToolOutcome ended;
                    lock (_gate)
                        ended = _tools.EndCallNow("the caller said goodbye");
                    Trace(reply, "end_call", "{}", ended);
                }
                // the caller said they are finished and the model ended the call without a word (seen live: "That's all." and the line went dead): the flow's goodbye is said
                if (EndRequested && state.Sentences == 0 && Speak(Goodbye, reply, screen, state, spoken) is { } safeGoodbye)
                {
                    _logger.LogInformation("BRAIN [{Tag}] the call was ended with nothing said: the goodbye was said", _tag);
                    yield return safeGoodbye;
                }
                finished = true;
                break;
            }

            // a hand-off: the next request is the new flow's. It gets the hand-off and what was said in this round, nothing the old flow looked up, saved or asked
            var moved = !ReferenceEquals(roundSession, _active);
            if (moved)
            {
                roundMessages.Clear();
                call = new ToolCall(call?.Id ?? $"call_reply_{round + 1}", ReplyArgs.FunctionName, BrainTools.Json(new { hand_off = turn.HandOffTarget }));
            }
            var toolCall = call ?? new ToolCall($"call_reply_{round + 1}", ReplyArgs.FunctionName, arguments.Length > 0 ? arguments.ToString() : "{}");
            var result = new JsonObject
            {
                ["saved"] = moved ? new JsonArray() : turn.Saved,
                ["refused"] = moved ? new JsonArray() : turn.Refused,
                ["spoken_to_the_caller_so_far"] = (moved ? spoken.ToString(charsBeforeRound, spoken.Length - charsBeforeRound) : spoken.ToString()).Trim(),
                ["instruction"] = string.Join(" ", instructions) + " " + Policy.Policy.Current.Text("roundHeardNote"),
            };
            if (turn.SubmitRefusal is not null)
                result["submit"] = turn.SubmitRefusal;
            if (turn.HandOffResult is not null)
                result["hand_off"] = turn.HandOffResult;
            if (turn.LookupResult is not null)
                result["lookup"] = turn.LookupResult;
            roundMessages.Add(ChatMessage.AssistantCalling("", [toolCall]));
            roundMessages.Add(ChatMessage.ToolResult(toolCall.Id, result.ToJsonString()));
        }

        if (!finished)
        {
            _logger.LogWarning("BRAIN [{Tag}] stopped after {Rounds} rounds without a final answer: the fallback line is said so that the caller is not left in silence", _tag, rounds);
            if (Speak(FallbackText, reply, screen, state, spoken) is { } fallback)
                yield return fallback;
        }
        reply.Text = spoken.ToString().Trim();
    }
}
