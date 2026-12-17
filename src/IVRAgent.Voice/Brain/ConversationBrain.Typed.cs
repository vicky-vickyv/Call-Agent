using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Knowledge;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// A typed entry that is the one thing the flow is waiting for (a passcode) is checked, and answered when it checks out, by the SYSTEM: no request to the model.
// The flow's "typedAnswer" names the verifying query, the argument the keys are for, and the line to say (a template over what the verification found, see
// Flows/README.md). Measured live: the model's two requests for a typed passcode cost about 1.6 s before the first word; the check and the lookups the flow
// fetches at the verification take about 40 ms.
//
// Only when it checks out (one row): a wrong entry costs a try, and the model words it. That one is not asked again: the result goes into the model's request as
// if the model had asked for the lookup itself, so a miss is counted once and the model answers from it in ONE request.
// What a key press is for, right now (ConversationBrain.KeypadUse)
public enum KeypadUse
{
    None,       // nothing asks for keys: ignored
    Menu,       // the flow's keypad menu: a lone key is a menu key
    Passcode,   // the flow waits for a typed passcode (typedAnswer)
    Number,     // the flow is asking for a phone number (a field of kind "phone"): typed digits are the caller's words
}

public sealed partial class ConversationBrain
{
    // The keys of a typed entry that holds only digits (a passcode), else null
    private static string? DigitsOf(string? text)
    {
        if (!KeypadText.IsTyped(text))
            return null;
        var keys = text![KeypadText.Marker.Length..].Trim();
        return keys.Length is >= 1 and <= 20 && keys.All(char.IsAsciiDigit) ? keys : null;
    }

    private sealed record TypedOutcome(string? Line, IReadOnlyList<ChatMessage> Seed, string Key);

    // Null: this turn is not such an entry (the normal request follows)
    private async Task<TypedOutcome?> TryTypedAnswerAsync(BrainReply reply, CancellationToken ct)
    {
        BrainTools tools;
        BrainTools.LookupPlan plan;
        LookupRequest request;
        FlowTypedAnswer config;
        lock (_gate)
        {
            if (_flow.TypedAnswer is not { } typed
                || _flow.Queries.FirstOrDefault(q => q.Name.Equals(typed.Query, StringComparison.OrdinalIgnoreCase)) is not { Remember.Count: > 0 } verifying
                || verifying.Remember.Keys.Any(k => _lookups.TryGet(k, out _)))   // already verified: keys typed now are not a passcode
                return null;
            if (_history.Count == 0 || _history[^1] is not { Role: "user" } latest || DigitsOf(latest.Content) is not { } digits)
                return null;
            config = typed;
            request = new LookupRequest(typed.Query, new Dictionary<string, string> { [typed.Argument] = digits });
            tools = _tools;
            plan = tools.PrepareLookup(request);
        }
        // not runnable now (locked after too many wrong tries, the number is not on file, already verified): the model handles it as before
        if (plan.Query is null)
            return null;

        var key = BrainTools.LookupKey(request);
        _logger.LogInformation("TOOL [{Tag}] the typed entry is checked by the system as lookup {Query} (no request to the model)", _tag, request.Query);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (resultJson, logLine) = await TimedLookupAsync(tools.RunLookupAsync(plan, ct), reply, started);
        _logger.LogInformation("TOOL [{Tag}] {Log}", _tag, logLine);
        reply.Tools.Add(new ToolTrace("lookup", BrainTools.Json(new { query = request.Query, args = request.Args.Keys }), resultJson, logLine));
        _lookups.AddFacts(NumberGuard.FactsIn(resultJson));
        _lookups.AddWords(NameWatch.WordsIn(resultJson));

        var verified = JsonNode.Parse(resultJson) is JsonObject json && json["verified"]?.GetValue<bool>() == true;
        string? line = null;
        bool lean;
        lock (_gate)
        {
            lean = _flow.IsLean;
            if (verified)
                line = RenderTyped(config.Say);
        }
        if (verified && line is null)
            _logger.LogWarning("BRAIN [{Tag}] the typedAnswer line could not be filled from what the verification found: the model answers instead", _tag);

        // the lean mode: the model's request holds the call of the verifying query and its result, as if it had asked
        if (lean)
        {
            var leanCall = new ToolCall("call_typed_1", request.Query, JsonSerializer.Serialize(request.Args));
            return new TypedOutcome(line, [ChatMessage.AssistantCalling("", [leanCall]), ChatMessage.ToolResult(leanCall.Id, LeanVerified(resultJson))], key);
        }

        // the model asks for nothing again: its request holds the lookup and its result as if it had asked
        var args = JsonSerializer.Serialize(new { lookup = new { query = request.Query, args = request.Args.Select(a => new { name = a.Key, value = a.Value }) }, say = "" });
        var call = new ToolCall("call_typed_1", ReplyArgs.FunctionName, args);
        var result = new JsonObject
        {
            ["saved"] = new JsonArray(),
            ["refused"] = new JsonArray(),
            ["spoken_to_the_caller_so_far"] = "",
            ["instruction"] = Policy.Policy.Current.Text("roundLookupResult") + " " + Policy.Policy.Current.Text("roundHeardNote"),
            ["lookup"] = JsonNode.Parse(resultJson),
        };
        return new TypedOutcome(line, [ChatMessage.AssistantCalling("", [call]), ChatMessage.ToolResult(call.Id, result.ToJsonString())], key);
    }

    // {name} (what the call knows or the verification remembered), {query.column} (the first row a lookup of this call found),
    // {query.column:one|many} (that number with its noun: "1 project", "4 projects"), [ ...optional... ] (shown when everything inside it has a value).
    // Null when a part that is not optional has no value: the line would be wrong, so the model answers.
    private string? RenderTyped(string template)
    {
        var rows = _lookups.ForPrompt(LookupState.PromptChars).ToDictionary(l => l.Name, l => l.RowsJson, StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in TextTemplate.Columns(template))
        {
            var forms = column.Split(':', 2);
            var name = forms[0].Trim();
            string? value = null;
            var dot = name.IndexOf('.');
            if (dot > 0)
            {
                if (rows.TryGetValue(name[..dot], out var json) && FirstRowValue(json, name[(dot + 1)..]) is { } cell)
                    value = cell;
            }
            else
                value = _lookups.Known.TryGetValue(name, out var known) ? known : _lookups.TryGet(name, out var remembered) ? remembered : null;

            if (string.IsNullOrWhiteSpace(value))
                continue;
            if (forms.Length == 2)
            {
                var nouns = forms[1].Split('|');
                if (nouns.Length != 2 || !decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number))
                    continue;
                value = $"{value.Trim()} {(number == 1 ? nouns[0] : nouns[1]).Trim()}";
            }
            values[column] = value;
        }
        var required = TextTemplate.RequiredColumns(template);
        if (required.Any(c => !values.ContainsKey(c)))
            return null;
        var line = TextTemplate.Render(template, values);
        return line.Length == 0 ? null : line;
    }

    private static string? FirstRowValue(string rowsJson, string column)
    {
        try
        {
            using var doc = JsonDocument.Parse(rowsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0 || doc.RootElement[0].ValueKind != JsonValueKind.Object)
                return null;
            foreach (var property in doc.RootElement[0].EnumerateObject())
                if (property.Name.Equals(column, StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.ToString();
        }
        catch (JsonException)
        {
            // rows that are not JSON have no first row
        }
        return null;
    }

    // The flow's next follow-up question when the reply so far does not end with one (and the caller is verified, nothing was saved, handed over or ended); else null
    private string? FollowUpFor(string spokenSoFar, Turn turn)
    {
        lock (_gate)
        {
            if (_flow.FollowUp is not { Lines.Count: > 0 } followUp || EndRequested || turn.EndCall || turn.Submitted || turn.HandOffResult is not null
                || turn.Refused.Count > 0 || turn.SubmitRefusal is not null || spokenSoFar.TrimEnd().EndsWith('?'))
                return null;
            if (!string.IsNullOrWhiteSpace(followUp.When) && !_lookups.TryGet(followUp.When, out _))
                return null;
            return followUp.Lines[_followUpsSaid++ % followUp.Lines.Count].Trim();
        }
    }

    // The menu as this caller hears it (FlowMenu.SayTo: the keys their number gives them); "" when the flow has no menu
    public string MenuSay()
    {
        lock (_gate)
            return _flow.Menu?.SayTo(_lookups.Known) ?? "";
    }

    // What a key press can be right now. The keypad is listened to only where a flow asks for keys: its menu, a passcode it waits for,
    // or a phone number it is asking for. Anywhere else a key is ignored: it does not stop the agent and does not reach the model.
    public KeypadUse KeysWanted()
    {
        lock (_gate)
        {
            if (_flow.Menu is not null)
                return KeypadUse.Menu;
            if (ExpectsTypedPasscode())
                return KeypadUse.Passcode;
            if (!_memory.RequestSubmitted && PhoneField() is not null)
                return KeypadUse.Number;
            return KeypadUse.None;
        }
    }

    // The flow's detail that is a phone number (typed on the keypad), or null. Under the brain's lock.
    private FlowField? PhoneField() => _flow.Fields.FirstOrDefault(f => f.Kind.Equals("phone", StringComparison.OrdinalIgnoreCase));

    // A phone number typed on the keypad is saved by the SYSTEM before the model is asked: keys are exact, so nothing is left to hear or guess (seen live: a number said in
    // pieces over several turns was refused again and again, and a wrong one was saved). The model then sees it known in the call's state. Null when there was none.
    private string? SaveTypedNumber()
    {
        lock (_gate)
        {
            if (_history.LastOrDefault(m => m.Role == "user")?.Content is not { } said || !KeypadText.IsTyped(said) || _memory.RequestSubmitted || PhoneField() is not { } field
                || ExpectsTypedPasscode())
                return null;
            var digits = new string(said.Where(char.IsAsciiDigit).ToArray());
            var outcome = _tools.SaveDetail(field.Name, digits);
            _logger.LogInformation("TOOL [{Tag}] the number typed on the keypad: {Log}", _tag, outcome.LogLine);
            return outcome.LogLine;
        }
    }

    // The flow's typedAnswer can run now: the caller is not verified yet, the verification is not closed after too many wrong tries,
    // and it needs nothing the call does not know (a number that is not on file is never asked for a passcode). Under the brain's lock.
    private bool ExpectsTypedPasscode()
    {
        if (_flow.TypedAnswer is not { } typed
            || _flow.Queries.FirstOrDefault(q => q.Name.Equals(typed.Query, StringComparison.OrdinalIgnoreCase)) is not { Remember.Count: > 0 } verifying)
            return false;
        if (verifying.Remember.Keys.Any(k => _lookups.TryGet(k, out _)))
            return false;
        if (_lookups.Misses(verifying.AttemptGroup ?? verifying.Name) >= verifying.MaxAttempts)
            return false;
        return !LookupState.NeedsUnknown(_flow, verifying, _lookups.Known);
    }

    // The line of a menu key: the flow's own for a caller the number told us about ("sayKnown", filled from what the call knows), else "say"
    public string MenuLine(FlowMenuOption option)
    {
        lock (_gate)
        {
            var knownHere = string.IsNullOrWhiteSpace(option.KnownBy)
                ? _lookups.Known.Count > 0
                : _lookups.Known.TryGetValue(option.KnownBy.Trim(), out var by) && !string.IsNullOrWhiteSpace(by);
            if (!string.IsNullOrWhiteSpace(option.SayKnown) && knownHere)
            {
                var known = _lookups.Known.ToDictionary(k => k.Key, k => (string?)k.Value, StringComparer.OrdinalIgnoreCase);
                var line = TextTemplate.Render(option.SayKnown, known);
                if (line.Length > 0 && !TextTemplate.RequiredColumns(option.SayKnown).Any(c => !known.ContainsKey(c)))
                    return line;
            }
            return option.Say!.Trim();
        }
    }
}
