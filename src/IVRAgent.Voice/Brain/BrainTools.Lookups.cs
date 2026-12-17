using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Application.Calendar;
using IVRAgent.Voice.Phone;
using IVRAgent.Voice.Flows;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// The flow's lookups: planning one (what it needs, whether it may run), recognising the caller, running it, prefetching what a verification
// unlocks, and the key terms it teaches the ears. Part of BrainTools (BrainTools.cs).
public sealed partial class BrainTools
{
    // AsksCaller: the lookup was not run only because the caller has not yet said what it needs (a passcode), and the model offered no value of its own
    // for it: the words it wrote with the lookup, which ask for it, can be spoken. (A value the model made up is another matter: it is told, in a second request.)
    // System: a query the application answers itself (FlowQuery.System): it is "run" without a database, and the caller hears "let me check" like for any lookup
    // Answered: the lookup was answered from what this call already looked up (it found something), so what it is about is in hand again
    public sealed record LookupPlan(DataQuery? Query, IReadOnlyDictionary<string, string?> Values, string? EarlyResult, string LogLine, FlowQuery? Source = null, bool AsksCaller = false, bool FromMemory = false, bool System = false, bool Answered = false)
    {
        public bool Runs => Query is not null || System;
    }

    // Works out what to run: the query of that name and a value for each of its @parameters. An argument the model gave (and, when the
    // argument has a kind, that the caller really said), else what the call knows, else a value an earlier verifying lookup remembered,
    // else a detail already collected. Reads the memory, so the brain calls it under its lock. A value that is missing is never guessed:
    // the model is told to ask the caller, or to verify the caller first.
    // fresh: never answered from what this call already looked up (a template of the lean mode always runs: its result is the application's own, see TemplateAnswer)
    public LookupPlan PrepareLookup(LookupRequest request, bool fresh = false)
    {
        var query = _flow.Queries.FirstOrDefault(q => q.Name.Equals(request.Query, StringComparison.OrdinalIgnoreCase));
        if (query is { IsSystem: true })
            return PrepareSystem(query, request);
        if (query is null || _data is null)
            return new LookupPlan(null, new Dictionary<string, string?>(),
                Json(new { ok = false, error = $"there is no lookup called '{request.Query}'", available = _flow.Queries.Select(q => q.Name) }),
                $"lookup {request.Query} refused: no such lookup");

        // a verifying query that has been missed too often is closed for the rest of the call
        if (query.Remember.Count > 0 && _lookups.Misses(query.AttemptGroup ?? query.Name) >= query.MaxAttempts)
            return new LookupPlan(null, new Dictionary<string, string?>(),
                Json(new { ok = false, locked = true, instruction = Policy.Policy.Current.Text("lookupLocked") }),
                $"lookup {query.Name} refused: too many wrong attempts", query);

        // a template's slots (choices, a number, words, a period): the model's value is checked and turned into the parameter(s) here; a value outside the slot is refused
        var slots = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in query.Args.Where(IsSlot))
        {
            if (slot.Kinds is not null)
                slots[$"{slot.Name}_kinds"] = request.Args.GetValueOrDefault($"{slot.Name}_kinds") ?? "";   // the application's own (ResolveNamesAsync): the model's arguments hold no such value
            var given = request.Args.TryGetValue(slot.Name, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : null;
            if (given is null && (slot.Words == 0 || slot.Default is null))
            {
                if (slot.Words == 0)
                    continue;   // not given: its default (or asked for) below, like any argument
                return new LookupPlan(null, new Dictionary<string, string?>(),
                    Json(new { ok = false, missing = slot.Name, instruction = T("lookupMissingArgument", ("missing", slot.Describe.Trim().TrimEnd('.'))) }),
                    $"lookup {query.Name} needs {slot.Name}", query, AsksCaller: true);
            }
            if (slot.Names is not null)
            {
                slots[slot.Name] = given!.StartsWith('|') ? given : $"|{given}|";
                continue;
            }
            if (SlotValue(slot, given, slots) is { } refused)
                return new LookupPlan(null, new Dictionary<string, string?>(),
                    Json(new { ok = false, refused = slot.Name, allowed = refused, instruction = T("lookupSlotRefused", ("name", slot.Name), ("allowed", refused)) }),
                    $"lookup {query.Name} refused: {slot.Name} is not one of its values", query);
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        FlowQuery? verifier = null;   // the query that would supply a value we do not have yet
        var missingKnown = false;     // a value that only the recognising query supplies
        var offeredAndRefused = false;   // the model gave a value for an argument and it was not what the caller said
        foreach (var name in SqlGuard.Parameters(query.Sql))
        {
            if (slots.TryGetValue(name, out var slotValue))
            {
                values[name] = slotValue;
                continue;
            }
            var arg = query.Args.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            string? value;
            if (arg is not null)
            {
                value = request.Args.TryGetValue(name, out var given) && !string.IsNullOrWhiteSpace(given) ? given.Trim() : null;
                if (value is not null && !string.IsNullOrWhiteSpace(arg.Kind) && _callerWords is not null
                    && !Grounding.Check(new FlowField { Name = arg.Name, Label = arg.Describe, Kind = arg.Kind.Equals("digits", StringComparison.OrdinalIgnoreCase) ? "phone" : arg.Kind }, value, _callerWords()).Ok)
                    value = null;   // not what the caller said: a made-up passcode is as good as none

                // A number-like argument (digits, phone) that holds no digit at all is not a number the caller said, whatever the words are ("It's done.",
                // "I pressed the keypad"): it is not checked against the database and it costs no try. Seen live: a caller lost 2 of 3 tries without
                // saying a passcode. The model is told to ask for it, as for any value that was not said.
                if (value is not null && (arg.Kind?.Equals("digits", StringComparison.OrdinalIgnoreCase) == true || arg.Kind?.Equals("phone", StringComparison.OrdinalIgnoreCase) == true)
                    && !SpokenNumbers.ToDigits(value).Any(char.IsAsciiDigit))
                    value = null;
                if (value is null && request.Args.TryGetValue(name, out var offered) && !string.IsNullOrWhiteSpace(offered))
                    offeredAndRefused = true;

                // an argument the model left out that this query HOLDS (the quote the call is about): it is the one in hand, the same as when the caller says "that one"
                if (string.IsNullOrWhiteSpace(value) && !offeredAndRefused
                    && query.Holds.FirstOrDefault(h => h.Value.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Key: { } heldKey }
                    && _lookups.Held.TryGetValue(heldKey, out var inHand))
                    value = inHand;
            }
            else
                value = _context.Value(name) ?? (_lookups.TryGet(name, out var remembered) ? remembered : null)
                        ?? (_memory.Known.TryGetValue(name, out var known) ? known : null);

            // an optional argument the model did not give: its default (a filter that does not narrow); never when the model offered a value that was refused
            if (string.IsNullOrWhiteSpace(value) && arg?.Default is { } fallback && !offeredAndRefused)
            {
                values[name] = fallback;
                continue;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                if (arg is null && _flow.Queries.Any(q => q.Know.ContainsKey(name)))
                    missingKnown = true;
                verifier ??= arg is null ? _flow.Queries.FirstOrDefault(q => q.Remember.ContainsKey(name)) : null;
                missing.Add(arg is not null ? T("lookupMissingItem", ("name", name), ("describe", arg.Describe.Trim().TrimEnd('.'))) : _flow.Fields.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Label ?? name);
            }
            else
                values[name] = value;
        }

        // a value only a recognised caller has (known from the number) and this caller's number is not on file: not a thing to ask the caller for
        // ... nor is a value only a verification gives, when that verification itself needs a number on file this call does not have (seen live on key 4: a stranger's
        // lookup was answered "verify first with verify_passcode", and the model asked them for a passcode)
        if (missingKnown || (verifier is not null && LookupState.NeedsUnknown(_flow, verifier, _lookups.Known)))
            return new LookupPlan(null, values,
                Json(new { ok = false, not_available = true, instruction = Policy.Policy.Current.Text("lookupNeedsRecognition") }),
                $"lookup {query.Name} refused: the caller's number is not on file", query);

        if (verifier is not null)
            return new LookupPlan(null, values,
                Json(new
                {
                    ok = false, needs_verification = true, verify_with = verifier.Name,
                    instruction = T("lookupNeedsVerification", ("needs", string.Join(" and ", verifier.Args.Select(a => a.Describe.Trim().TrimEnd('.')))), ("query", verifier.Name)),
                }),
                $"lookup {query.Name} needs verification first ({verifier.Name})", query);

        if (missing.Count > 0)
            return new LookupPlan(null, values,
                Json(new { ok = false, missing, instruction = T("lookupMissingArgument", ("missing", string.Join(" and ", missing))) }),
                $"lookup {query.Name} needs {string.Join(", ", missing.Select(m => m.Split(' ')[0]))}", query, AsksCaller: !offeredAndRefused);

        // the same lookup with the same values has already been answered in this call (or was fetched at the verification): no database, no wait
        if (!fresh && query.Remember.Count == 0 && _lookups.TryGetResult(ResultKey(query.Name, values), out var earlier))
            return new LookupPlan(null, values, earlier.ResultJson, $"lookup {query.Name} answered from what this call already looked up (no database)", query, FromMemory: query.Args.Count == 0, Answered: true);   // only rows the prompt holds for sure (the newest of each query; one with arguments may be an older answer)

        var like = query.Args.Where(a => a.Like).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new LookupPlan(new DataQuery(query.Name, query.Connection, query.Sql, query.MaxRows, 5, like), values, null, $"lookup {query.Name}", query);
    }

    // A template's argument with a kind of its own (FlowQueryArg: choices, min/max, words, since)
    public static bool IsSlot(FlowQueryArg arg) => arg.Choices.Count > 0 || arg.Min is not null || arg.Max is not null || arg.Words > 0 || arg.Since || arg.Names is not null;

    // The parameter(s) of one slot from the model's value, into slots; null when it fits, else the values that are allowed (for the refusal)
    private static string? SlotValue(FlowQueryArg slot, string? given, Dictionary<string, string?> slots)
    {
        if (slot.Words > 0)
        {
            var words = (given ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(slot.Words).ToList();
            for (var i = 1; i <= slot.Words; i++)
                slots[$"{slot.Name}_{i}"] = i <= words.Count ? SqlGuard.EscapeLike(WordStem(words[i - 1])) : "";
            return null;
        }
        if (slot.Choices.Count > 0)
        {
            var choice = slot.Choices.FirstOrDefault(c => c.Equals(given, StringComparison.OrdinalIgnoreCase));
            if (choice is null)
                return string.Join(", ", slot.Choices);
            slots[slot.Name] = choice;
            return null;
        }
        if (slot.Since)
        {
            var today = DateTime.Today;
            DateTime? since = given?.ToLowerInvariant() switch
            {
                "7 days" => today.AddDays(-7),
                "30 days" => today.AddDays(-30),
                "90 days" => today.AddDays(-90),
                "this month" => new DateTime(today.Year, today.Month, 1),
                "this year" => new DateTime(today.Year, 1, 1),
                _ => null,
            };
            if (since is null)
                return string.Join(", ", FlowQueryArg.Periods);
            slots[slot.Name] = since.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            return null;
        }
        // a whole number in range ("three" is 3: the caller's own words may reach it)
        var digits = SpokenNumbers.ToDigits(given ?? "");
        if (!int.TryParse(digits, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number)
            || (slot.Min is { } min && number < min) || (slot.Max is { } max && number > max))
            return $"a whole number from {slot.Min ?? 0} to {slot.Max?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "any"}";
        slots[slot.Name] = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    // A word as it is looked for: its beginning without a plural ending, so "accessories" and "accessory" both find "Pipe Accessories", "switches" finds "Transfer Switch".
    // What is cut is only ever an ending, so the word itself still matches what it is part of. A short code (UPS, ATS) is left as it is.
    public static string WordStem(string word)
    {
        var w = word.Trim('"', '\'', ',', '.', '?', '!', '(', ')');
        var low = w.ToLowerInvariant();
        bool Ends(params string[] endings) => endings.Any(e => low.EndsWith(e, StringComparison.Ordinal));
        if (w.Length < 4)
            return w;
        if (w.Length > 4 && Ends("ies"))
            return w[..^3];
        if (w.Length > 4 && Ends("sses", "shes", "ches", "xes", "zes"))
            return w[..^2];
        if (Ends("s") && (char.IsUpper(w[^2]) && char.IsLower(w[^1]) || !Ends("ss", "us", "is")))   // "PDUs" is a code and its plural
            return w[..^1];
        if (w.Length > 4 && Ends("y") && !"aeiou".Contains(low[^2]))
            return w[..^1];
        return w;
    }

    // Is this one of the names? The whole of what was said is part of it, or (a words slot) every word is: a word of 3 letters or fewer as a whole word (or its plural)
    private static bool IsNamed(string name, IReadOnlyList<string> words) => words.All(w =>
        w.Length > 3 ? name.Contains(w, StringComparison.OrdinalIgnoreCase)
        : System.Text.RegularExpressions.Regex.IsMatch(name, $"(?<![a-z0-9]){System.Text.RegularExpressions.Regex.Escape(w)}s?(?![a-z0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    // ── the caller's words and the data's names ─────────────────────────────

    // What the model's values became: Args go to the query, Asked to the result's looked_for; TakenAs: what was said and the names it stands for; Also: the same query with the words
    // as they were said (FlowQuery.Also), its rows minus Names; Unsure: the answer when it is not clear which name was meant (nothing is run)
    public sealed record NameResolution(Dictionary<string, string> Args, Dictionary<string, string> Asked, Dictionary<string, object> TakenAs, string? Unsure = null, string? Note = null,
        LookupRequest? Also = null, IReadOnlyList<string>? AlsoNot = null, string? Words = null);

    // The names the caller's words stand for (NameMatch), for the arguments that name one of the caller's own things: what the model gave is only ever compared with THEIR names
    public async Task<NameResolution> ResolveNamesAsync(LookupRequest request, CancellationToken ct)
    {
        var query = _flow.Queries.First(q => q.Name.Equals(request.Query, StringComparison.OrdinalIgnoreCase));
        var args = request.Args.Where(a => query.Args.Any(x => x.Name.Equals(a.Key, StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(a.Value))
            .ToDictionary(a => a.Key, a => a.Value.Trim(), StringComparer.OrdinalIgnoreCase);
        var asked = new Dictionary<string, string>(args, StringComparer.OrdinalIgnoreCase);
        var takenAs = new Dictionary<string, object>();
        var notes = new List<string>();
        var generic = Policy.Policy.Current.GenericWords;

        foreach (var arg in query.Args.Where(a => args.ContainsKey(a.Name)))
        {
            var listName = arg.Names ?? query.Named.GetValueOrDefault(arg.Name);
            if (listName is null || arg.Words > 0 || await NamesAsync(listName, ct) is not { } theirs)
                continue;
            var said = args[arg.Name];
            var match = NameMatch.Find(said, theirs, AlsoCalled(listName), generic);
            if (match.How is NameMatch.How.Unsure || (match.Taken && arg.Names is null && match.Names.Count > 1 && !match.Names.All(n => n.Contains(said, StringComparison.OrdinalIgnoreCase))))
            {
                _lookups.AddWords(NameWatch.WordsIn(string.Join(' ', match.Names)));
                return new NameResolution(args, asked, takenAs, Json(new { ok = false, unclear = arg.Name, said, may_be = match.Names, instruction = T("templateUnsure") }), $"\"{said}\" may be {string.Join(" or ", match.Names)}");
            }
            if (!match.Taken)
            {
                notes.Add($"\"{said}\" is none of {listName}");   // for the flow's alsoCalled: what callers say that nothing stands for
                continue;
            }
            if (arg.Names is not null)
            {
                args[arg.Name] = $"|{string.Join('|', match.Names)}|";
                asked[arg.Name] = string.Join(", ", match.Names);
                ShowAll(args, match.Names.Count);
            }
            else if (match.Names.Count == 1 && !match.Names[0].Contains(said, StringComparison.OrdinalIgnoreCase))
                args[arg.Name] = asked[arg.Name] = match.Names[0];
            if (match.Names.Count > 1 || !match.Names[0].Contains(said, StringComparison.OrdinalIgnoreCase))
                takenAs[said] = match.Names;
            if (match.How != NameMatch.How.Same || match.Names.Count > 1)
                notes.Add($"\"{said}\" -> {string.Join(" + ", match.Names)} ({match.How})");
        }

        // words that are the everyday name of a kind: the kind is looked for, not the letters
        LookupRequest? also = null;
        IReadOnlyList<string>? alsoNot = null;
        string? words = null;
        foreach (var arg in query.Args.Where(a => a.Kinds is not null && args.ContainsKey(a.Name)))
        {
            var said = words = args[arg.Name];
            if (await NamesAsync(arg.Kinds!, ct) is not { } kinds || NameMatch.Find(said, kinds, AlsoCalled(arg.Kinds!), generic, head: true) is not { Taken: true } match)
                continue;
            var names = $"|{string.Join('|', match.Names)}|";
            if (query.Args.FirstOrDefault(a => arg.Kinds!.Equals(a.Names, StringComparison.OrdinalIgnoreCase) && !args.ContainsKey(a.Name)) is { } own)
            {
                if (own.Name.Equals(query.Also, StringComparison.OrdinalIgnoreCase))
                {
                    also = new LookupRequest(query.Name, args.Where(a => !a.Key.Equals("top", StringComparison.OrdinalIgnoreCase)).ToDictionary(a => a.Key, a => a.Value, StringComparer.OrdinalIgnoreCase));
                    alsoNot = match.Names;
                }
                args[own.Name] = names;
                asked[own.Name] = string.Join(", ", match.Names);
                args.Remove(arg.Name);
                asked.Remove(arg.Name);
                ShowAll(args, match.Names.Count);
            }
            else
                args[$"{arg.Name}_kinds"] = names;
            takenAs[said] = match.Names;
            notes.Add($"\"{said}\" -> {string.Join(" + ", match.Names)} ({match.How})");
        }
        return new NameResolution(args, asked, takenAs, null, notes.Count > 0 ? string.Join("; ", notes) : null, also, alsoNot, words);
    }

    // Several names were meant: a "top 1" the model gave would show only one of them
    private static void ShowAll(Dictionary<string, string> args, int names)
    {
        if (names > 1 && args.TryGetValue("top", out var top) && int.TryParse(top, System.Globalization.CultureInfo.InvariantCulture, out var rows) && rows < names)
            args.Remove("top");
    }

    private IReadOnlyDictionary<string, List<string>>? AlsoCalled(string listName) =>
        _flow.Queries.FirstOrDefault(q => q.Name.Equals(listName, StringComparison.OrdinalIgnoreCase))?.AlsoCalled;

    // ── a template of the lean mode ─────────────────────────────────────────

    // Runs one template the model named (prepared by PrepareLookup) and gives the model what the APPLICATION makes of the rows: the values ready to speak, the total,
    // the ratios and differences the flow names (worked out here, never by the model), and the caller's own choices when what they named finds nothing.
    // asked: the values as the model gave them, for the result's looked_for
    // names: what the caller's words turned out to stand for (ResolveNamesAsync); also: its Also, prepared
    public async Task<(string ResultJson, string LogLine)> RunTemplateAsync(LookupPlan plan, IReadOnlyDictionary<string, string> asked, CancellationToken ct, NameResolution? names = null, LookupPlan? also = null)
    {
        if (plan.EarlyResult is { } early)
            return (early, plan.LogLine);
        if (plan.Query is null || plan.Source is null || _data is null)
            return (Json(new { ok = false, error = "not available" }), $"{plan.LogLine} not run");
        // a list and how its matches are split are asked with the same values, at the same time
        var splitTask = plan.Source.Split is { Length: > 0 } splitName && _flow.Queries.FirstOrDefault(q => q.Name.Equals(splitName, StringComparison.OrdinalIgnoreCase)) is { } companion
            ? _data.QueryAsync(new DataQuery(companion.Name, companion.Connection, companion.Sql, companion.MaxRows, 5, companion.Args.Where(a => a.Like).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)),
                plan.Values, _context.Tag, ct)
            : null;
        var alsoTask = also?.Query is { } alsoQuery ? _data.QueryAsync(alsoQuery, also.Values, _context.Tag, ct) : null;
        var result = await _data.QueryAsync(plan.Query, plan.Values, _context.Tag, ct);
        var alsoRows = alsoTask is not null && await alsoTask is { Ok: true } found ? found.Rows : [];
        var split = splitTask is null ? null : await splitTask;
        if (!result.Ok)
            return (Json(new { ok = false, error = "the lookup is not available right now", instruction = T("lookupUnavailable") }), $"{plan.LogLine} failed");
        LearnKeyterms(plan.Source, result.Rows);
        Hold(plan);

        // a name that is none of the caller's own (FlowQuery.Named): said as such, with what they do have
        var notTheirs = new List<string>();
        var choices = new List<string>();
        foreach (var (argument, list) in plan.Source.Named)
        {
            var arg = plan.Source.Args.First(a => a.Name.Equals(argument, StringComparison.OrdinalIgnoreCase));
            if (arg.Names is not null)
            {
                var given = (plan.Values.GetValueOrDefault(arg.Name) ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries);
                if (given.Length > 0 && await NamesAsync(list, ct) is { } own && !given.Any(g => own.Contains(g, StringComparer.OrdinalIgnoreCase)))
                {
                    notTheirs.Add(string.Join(" ", given));
                    choices.AddRange(own.Where(n => !choices.Contains(n)));
                }
                continue;
            }
            var words = (arg.Words > 0 ? Enumerable.Range(1, arg.Words).Select(i => plan.Values.GetValueOrDefault($"{arg.Name}_{i}")) : [plan.Values.GetValueOrDefault(arg.Name)])
                .Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!.Trim().Replace("[%]", "%").Replace("[_]", "_").Replace("[[]", "[")).ToList();
            if (words.Count == 0 || await NamesAsync(list, ct) is not { } theirs)
                continue;
            if (!theirs.Any(n => arg.Words > 0 ? IsNamed(n, words) : n.Contains(words[0], StringComparison.OrdinalIgnoreCase)))
            {
                notTheirs.Add(string.Join(" ", words));
                choices.AddRange(theirs.Where(n => !choices.Contains(n)));
            }
        }

        // words that find nothing at all: the closest names they do have, to ask which was meant
        IReadOnlyList<string> closest = [];
        if (result.Rows.Count == 0 && notTheirs.Count == 0 && names?.Words is { } said && names.TakenAs.Count == 0 && plan.Source.Nearest is { } nearest && await NamesAsync(nearest, ct) is { } known)
            closest = NameMatch.Closest(said, known, 3);

        var otherKinds = names?.AlsoNot is { } kinds && plan.Source.Also is { } column
            ? alsoRows.Where(r => !kinds.Contains(r.GetValueOrDefault(column), StringComparer.OrdinalIgnoreCase)).Select(r => (IReadOnlyDictionary<string, string?>)r.Take(2).ToDictionary(c => c.Key, c => c.Value)).ToList()
            : [];
        return (TemplateAnswer.Json(plan.Source, plan.Values, result, notTheirs, choices, asked, split is { Ok: true, Truncated: false } ? split.Rows : null, names?.TakenAs, otherKinds, closest),
            $"{plan.LogLine}: {result.Rows.Count} row(s) ({result.Ms} ms){(names?.Note is { } note ? $" [{note}]" : "")}");
    }

    // Every name a list query of the flow gives (its first column): what the verification fetched, else asked now. Null when it cannot be had, or may be cut (a full page):
    // then nobody is told that something is not theirs.
    private async Task<IReadOnlyList<string>?> NamesAsync(string listName, CancellationToken ct)
    {
        if (_flow.Queries.FirstOrDefault(q => q.Name.Equals(listName, StringComparison.OrdinalIgnoreCase)) is not { } list)
            return null;
        var rows = _lookups.RowsOf(list.Name);
        if (rows.Count == 0)
        {
            if (PrepareLookup(new LookupRequest(list.Name, new Dictionary<string, string>())) is not { Query: { } query } plan
                || await _data!.QueryAsync(query, plan.Values, _context.Tag, ct) is not { Ok: true } result)
                return null;
            rows = result.Rows;
        }
        return rows.Count >= list.MaxRows ? null : rows.Select(r => r.Values.FirstOrDefault()).OfType<string>().ToList();
    }

    // The queries that recognise the caller run once, as the call starts, on the call's own values (the number that called): no question to
    // the caller, no model. Exactly one row makes its columns KNOWN for the rest of the call; none, several, or a call without the number
    // leaves the caller unknown (and asked for everything). Known is never verified. Returns what to log (names of columns, never values).
    // Each realm (client database, FlowQuery.Realm) is checked at the same time as the others, its own queries in order; a realm the settings do not list
    // (Agent:RecognizeNumberFrom) is not checked at all.
    public async Task<string> RecogniseAsync(CancellationToken ct)
    {
        if (_data is null)
            return "";
        var realms = _flow.Queries.Where(q => q.IsRecognition)
            .GroupBy(q => q.Realm?.Trim() ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();
        var lines = await Task.WhenAll(realms.Select(realm => _context.Recognises(realm.Key)
            ? Task.Run(() => RecogniseRealmAsync(realm.ToList(), ct), ct)   // each on its own: one slow database does not hold up the others
            : Task.FromResult<IReadOnlyList<string>>([$"realm {realm.Key}: not checked (Agent:RecognizeNumberFrom does not list it)"])));
        return string.Join("; ", lines.SelectMany(l => l));
    }

    private async Task<IReadOnlyList<string>> RecogniseRealmAsync(IReadOnlyList<FlowQuery> queries, CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var query in queries)
        {
            var plan = PrepareLookup(new LookupRequest(query.Name, new Dictionary<string, string>()));
            if (plan.Query is null)
            {
                lines.Add($"{query.Name}: not run (the call has no value for it)");
                continue;
            }
            var result = await _data!.QueryAsync(plan.Query, plan.Values, _context.Tag, ct);
            if (!result.Ok)
                lines.Add($"{query.Name}: failed, the caller stays unknown");
            else if (result.Rows.Count != 1)
                lines.Add($"{query.Name}: {result.Rows.Count} row(s), the caller stays unknown ({result.Ms} ms)");
            else
            {
                var row = result.Rows[0];
                var known = query.Know.Where(m => row.TryGetValue(m.Value, out var v) && !string.IsNullOrWhiteSpace(v))
                    .Select(m => KeyValuePair.Create(m.Key, row[m.Value]!)).ToList();
                _lookups.SetKnown(known);
                lines.Add($"{query.Name}: the number is on file, known: {string.Join(", ", known.Select(k => k.Key))} ({result.Ms} ms)");
            }
        }
        return lines;
    }

    // What the caller said last (the structured mode's latest message), cut to a length
    private string LastWords(int max)
    {
        var words = KeypadText.Masked((_latestCallerWords?.Invoke() ?? "").Trim());   // keys typed on the keypad stay out of the result (and the record)
        return words.Length <= max ? words : words[..max];
    }

    // Runs it (outside the brain's lock: it waits for the database) and returns the JSON GPT is given
    public async Task<(string ResultJson, string LogLine)> RunLookupAsync(LookupPlan plan, CancellationToken ct)
    {
        if (plan.EarlyResult is { } early)
        {
            if (plan.Answered)
                Hold(plan);
            return (early, plan.LogLine);
        }
        if (plan.System)
            return await RunSystemAsync(plan, ct);
        var result = await _data!.QueryAsync(plan.Query!, plan.Values, _context.Tag, ct);
        if (!result.Ok)
            return (Json(new { ok = false, error = "the lookup is not available right now", instruction = Policy.Policy.Current.Text("lookupUnavailable") }),
                $"{plan.LogLine} failed");

        // a verifying query: exactly one row verifies the caller and its values are remembered; none is a miss (and is counted)
        if (plan.Source is { Remember.Count: > 0 } verifying)
        {
            if (result.Rows.Count == 1)
            {
                var row = result.Rows[0];
                _lookups.Remember(verifying.Remember.Where(m => row.TryGetValue(m.Value, out var v) && !string.IsNullOrWhiteSpace(v)).Select(m => KeyValuePair.Create(m.Key, row[m.Value]!)));
                var prefetched = await PrefetchAsync(verifying, ct);   // what the flow wants at hand once the caller is verified, fetched now and given in the same result
                return (Json(new
                {
                    ok = true, verified = true, rows = result.Rows,
                    prefetched = prefetched.Count == 0 ? null : prefetched,
                    their_last_message = LastWords(300),
                    instruction = T(prefetched.Count == 0 ? "lookupVerified" : "lookupVerifiedWithData"),
                }), $"{plan.LogLine}: verified ({result.Ms} ms){(prefetched.Count == 0 ? "" : $", {prefetched.Count} follow-up lookup(s) fetched: {string.Join(", ", prefetched.Keys)}")}");
            }
            if (result.Rows.Count == 0)
            {
                var misses = _lookups.AddMiss(verifying.AttemptGroup ?? verifying.Name);
                var left = Math.Max(0, verifying.MaxAttempts - misses);
                return (Json(new
                {
                    ok = true, verified = false, attempts_left = left,
                    instruction = Policy.Policy.Current.Text(left > 0 ? "lookupNotVerified" : "lookupNotVerifiedFinal"),
                }), $"{plan.LogLine}: not verified, attempt {misses} of {verifying.MaxAttempts} ({result.Ms} ms)");
            }
            return (Json(new { ok = true, verified = false, instruction = T("lookupSeveralMatches") }),
                $"{plan.LogLine}: more than one match ({result.Ms} ms)");
        }

        if (result.Rows.Count == 0)
            return (Json(new { ok = true, found = 0, instruction = _flow.Message("notFound") }),
                $"{plan.LogLine}: nothing found ({result.Ms} ms)");
        var answer = FoundJson(result, plan.Source);
        _lookups.PutResult(ResultKey(plan.Query!.Name, plan.Values), plan.Query.Name, RowsJson(result.Rows), answer);
        LearnKeyterms(plan.Source, result.Rows);
        Hold(plan);
        Interlocked.Exchange(ref _offeredGroups, plan.Source is { Groups: { } groups } source && ListFollowUps.AreGroups(result.Rows, groups) ? new OfferedGroups(source, plan.Values, result.Rows) : null);
        return (answer, $"{plan.LogLine}: {result.Rows.Count} row(s) ({result.Ms} ms)");
    }

    // The groups a list lookup gave instead of names (its flow "groups" setting, see ListFollowUps), with the values it ran with: the caller's next turn may pick one of them
    public sealed record OfferedGroups(FlowQuery Query, IReadOnlyDictionary<string, string?> Values, IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows);
    private OfferedGroups? _offeredGroups;

    // The groups last offered, taken once: they are for the caller's very next turn only (a later "cedar ridge" is a new question, not a pick)
    public OfferedGroups? TakeOfferedGroups() => Interlocked.Exchange(ref _offeredGroups, null);

    // The same lookup asked again with the same arguments: its key (what a reply already asked is not run again)
    public static string LookupKey(LookupRequest request) => ResultKey(request.Query, request.Args.ToDictionary(a => a.Key, a => (string?)a.Value));

    // The same lookup with the same values: the key of what this call already answered
    private static string ResultKey(string name, IReadOnlyDictionary<string, string?> values) =>
        name + "|" + string.Join(",", values.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => $"{v.Key}={v.Value}"));

    private static string RowsJson(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows) => System.Text.Json.JsonSerializer.Serialize(rows);

    private static string FoundJson(QueryResult result, FlowQuery? query) => Json(new
    {
        ok = true,
        found = result.Rows.Count,
        more_rows_exist = result.Truncated,
        matches_in_all = MatchesInAll(result.Rows, query?.Total),
        rows = result.Rows,
        instruction = Policy.Policy.Current.Text("lookupFound"),
    });

    // The flow's "total" column of a list lookup (how many match in all; the rows are only the first ones), given beside "found" so the model says it and not the
    // number of rows it sees. Seen live 2026-11-18: "There are 10 matches" for 156. Null when the query names no total column.
    public static string? MatchesInAll(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, string? totalColumn) =>
        totalColumn is not null && rows.Count > 0 && rows[0].TryGetValue(totalColumn, out var total) && !string.IsNullOrWhiteSpace(total) ? total : null;

    // The lookups a verifying query names (onVerified), run at once and in parallel, with the values it just remembered. Each answer is kept for the call; one that cannot run
    // (a value it needs is missing) or fails is left out, and the model can still ask for it.
    private async Task<Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, string?>>>> PrefetchAsync(FlowQuery verifying, CancellationToken ct)
    {
        var fetched = new Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, string?>>>(StringComparer.OrdinalIgnoreCase);
        var queries = verifying.OnVerified.Select(name => _flow.Queries.FirstOrDefault(q => q.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).OfType<FlowQuery>().ToList();
        if (queries.Count == 0)
            return fetched;

        var results = await Task.WhenAll(queries.Select(async query =>
        {
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in SqlGuard.Parameters(query.Sql))
            {
                var value = _context.Value(name) ?? (_lookups.TryGet(name, out var remembered) ? remembered : null);
                if (string.IsNullOrWhiteSpace(value))
                    return (Query: query, Values: values, Result: (QueryResult?)null);
                values[name] = value;
            }
            var data = await _data!.QueryAsync(new DataQuery(query.Name, query.Connection, query.Sql, query.MaxRows, 5), values, _context.Tag, ct);
            return (Query: query, Values: values, Result: data.Ok ? data : null);
        }));

        foreach (var (query, values, data) in results)
        {
            if (data is null)
                continue;
            _lookups.PutResult(ResultKey(query.Name, values), query.Name, RowsJson(data.Rows), data.Rows.Count == 0 ? Json(new { ok = true, found = 0, instruction = _flow.Message("notFound") }) : FoundJson(data, query));
            fetched[query.Name] = data.Rows;
            LearnKeyterms(query, data.Rows);
        }
        return fetched;
    }

    // What a lookup that found something is ABOUT (the flow query's "holds"): the value of that argument stays in hand for the rest of the call
    private void Hold(LookupPlan plan)
    {
        if (plan.Source is not { Holds.Count: > 0 } source)
            return;
        foreach (var (key, argument) in source.Holds)
            if (plan.Values.TryGetValue(argument, out var value) && !string.IsNullOrWhiteSpace(value))
                _lookups.Hold(key, value);
    }

    // The values of the column a query names as "keyterms" go to the speech recogniser (the call's own words: names it would otherwise mishear)
    private void LearnKeyterms(FlowQuery? query, IReadOnlyList<IReadOnlyDictionary<string, string?>> rows)
    {
        if (string.IsNullOrWhiteSpace(query?.Keyterms))
            return;
        var names = rows.Select(r => r.TryGetValue(query.Keyterms, out var value) ? value : null).OfType<string>().ToList();
        if (query.KeytermsShort)
            names.AddRange(names.Select(NameMatch.ShortForm).OfType<string>().Distinct().ToList());
        if (query.KeytermsParts)
            names.AddRange(names.SelectMany(n => NameMatch.Parts(n, Policy.Policy.Current.GenericWords)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        _lookups.AddKeyterms(names);   // a query gives at most 50 rows; the recogniser's own limit is applied where they are sent
    }
}
