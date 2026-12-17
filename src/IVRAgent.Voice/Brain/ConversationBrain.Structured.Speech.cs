using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// What is spoken: every sentence through the guard, the follow-up question and the sentences of a text. Part of the structured reply mode
// (ConversationBrain.Structured.cs).
public sealed partial class ConversationBrain
{
    // Screens one sentence and, if it may be spoken, notes it. Null: say nothing for it.
    // modelWords: the sentence is the MODEL's (not the system's): its figures must be ones a lookup gave
    // trusted: the application's own line that a time is on the calendar (said only after the calendar accepted it): the claim guard, which refuses "scheduled" in words the model writes, is not asked about it
    private string? Speak(string sentence, BrainReply reply, ReplyScreen screen, SpeechState state, StringBuilder spoken, bool modelWords = false, bool trusted = false)
    {
        var original = sentence;
        if (modelWords && _lookups.Facts is { Count: > 0 } facts && NumberGuard.Unsupported(sentence, facts).Except(state.CallerFigures).ToList() is { Count: > 0 } unsupported)
        {
            var substitute = Policy.Policy.Current.Text("numberNotInData");
            reply.Guarded.Add(sentence);
            reply.Tracing?.AddDecision("final_validation", new { check = "figure guard (NumberGuard)", result = "replaced", figures = unsupported });
            _logger.LogWarning("GUARD [{Tag}] replaced a sentence with a figure no lookup gave ({Figures}): \"{Sentence}\"", _tag, string.Join(", ", unsupported), sentence);
            if (substitute == screen.LastSubstitute)
                return null;
            screen.LastSubstitute = substitute;
            sentence = substitute;
        }
        if (modelWords && _lookups.Words is { Count: > 0 } known && NameWatch.Unknown(sentence, known, NameWatchIgnore()) is { Count: > 0 } unknownNames)
        {
            reply.Tracing?.AddDecision("final_validation", new { check = "name watch", result = "logged only", names = unknownNames });
            _logger.LogWarning("WATCH [{Tag}] a name no lookup of this call gave ({Names}): \"{Sentence}\"", _tag, string.Join(", ", unknownNames), sentence);
        }
        if ((trusted ? sentence : Screen(sentence, reply, screen)) is not { } safe)
            return null;
        if (!state.FirstText)
        {
            state.FirstText = true;
            reply.OnFirstText?.Invoke();
        }
        if (!state.FirstSentence)
        {
            state.FirstSentence = true;
            reply.OnFirstSentence?.Invoke();
        }
        state.Sentences++;
        spoken.Append(safe).Append(' ');
        reply.Tracing?.AddDecision("final_validation", new { check = "sentence screened", by = modelWords ? "model" : trusted ? "application (trusted)" : "application", index = state.Sentences, result = safe == original ? "spoken as written" : "spoken, replaced by a fixed line" });
        return safe;
    }

    // The figures the caller said in their last turn (none for keys typed on the keypad: a passcode is never said back). Under the brain's lock.
    private IReadOnlyList<decimal> CallerFigures() =>
        _history.LastOrDefault(m => m.Role == "user")?.Content is { Length: > 0 } said && !KeypadText.IsTyped(said) ? NumberGuard.NumbersIn(said) : [];

    // What is said while a lookup runs ("let me check that"), or null for nothing: once in a call or before every lookup (Agent:CheckingOncePerCall), only when the caller has
    // already waited (CheckingAfterMs), not in the replies right after one that had it (CheckingRest), and one of the lines of the policy or the flow, never the same one twice in a row (ShuffleChecking)
    private string? CheckingLine(SpeechState state)
    {
        lock (_gate)
        {
            if (_checkingRest > 0)
            {
                _checkingRest--;
                return null;
            }
            if ((_options.CheckingOncePerCall && _checkingSaidInCall) || Stopwatch.GetElapsedTime(state.StartedTs).TotalMilliseconds < _options.CheckingAfterMs)
                return null;
            var text = _tools.MessageText("checking");
            if (text != _checkingText)   // another flow, with its own lines
            {
                _checkingText = text;
                _checkingLines.Clear();
            }
            if (_checkingLines.Count == 0)
            {
                var lines = text.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (_options.ShuffleChecking)
                {
                    Random.Shared.Shuffle(lines);
                    if (lines.Length > 1 && lines[0] == _lastCheckingLine)
                        (lines[0], lines[^1]) = (lines[^1], lines[0]);
                }
                foreach (var line in lines)
                    _checkingLines.Enqueue(line);
            }
            if (!_checkingLines.TryDequeue(out var next))
                return null;   // the flow says nothing
            _checkingSaidInCall = true;
            _checkingRest = _options.CheckingRest;
            return _lastCheckingLine = next;
        }
    }

    // Words that are not names of the caller's data: the agent's own (its name, who it speaks for) and what the call knows of the caller (their first and last name from the number on file)
    private IReadOnlySet<string> NameWatchIgnore()
    {
        lock (_gate)
            return NameWatch.WordsIn($"{_flow.Persona.Name} {_flow.Organization} {string.Join(" ", _lookups.Known.Values)}").ToHashSet();
    }

    private void Trace(BrainReply reply, string name, string arguments, ToolOutcome outcome)
    {
        _logger.LogInformation("TOOL [{Tag}] {Log}", _tag, outcome.LogLine);
        reply.Tools.Add(new ToolTrace(name, arguments, outcome.ResultJson, outcome.LogLine));
    }

    // "Thanks." and the flow's own question for the first detail still missing; null when nothing is missing or it has no question
    private string? NextQuestion()
    {
        lock (_gate)
        {
            var next = _memory.MissingRequired.FirstOrDefault();
            var hint = _flow.Fields.FirstOrDefault(f => f.Name == next)?.Hint;
            return string.IsNullOrWhiteSpace(hint) ? null : $"{_tools.MessageText("thanks")} {hint.Trim()}".Trim();
        }
    }

    // Text the system speaks, cut into sentences like GPT's
    private List<string> SentencesOf(string text)
    {
        var chunker = new SentenceChunker(_options.SentenceMinChars);
        var sentences = new List<string>(chunker.Add(text + " "));
        if (chunker.Finish() is { } rest)
            sentences.Add(rest);
        return sentences;
    }
}
