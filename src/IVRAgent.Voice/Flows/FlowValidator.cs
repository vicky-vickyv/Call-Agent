using System.Text.RegularExpressions;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Knowledge;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Voice.Flows;

// Decides whether a flow file may be used. A flow that fails is not loaded (the previous version, if there was
// one, stays), and the log says what to fix. The checks that matter most:
//
//   • EVERY fixed phrase in the flow (greeting, goodbye, fallback, the lines to say, the replacement lines) is run
//     through the claim guard. A flow that makes the agent say "I've booked your demo" is refused, whoever wrote
//     it and however it was worded. The guarantee therefore holds for what a file says, not only for what GPT says.
//   • hand-offs lead to flows that exist, and what they carry exists in both.
//   • field names, kinds and {placeholders} are valid, so a typo is found at load time, not in the middle of a call.
public static partial class FlowValidator
{
    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase) { "text", "phone", "email" };

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_\-]*$")]
    private static partial Regex Slug();

    [GeneratedRegex(@"^[a-z][a-z0-9_]*$")]
    private static partial Regex Key();

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Placeholder();

    // Problems with one flow on its own (empty = fine). fileName is without ".flow.json" (null: do not compare).
    public static List<string> Validate(Flow flow, string? fileName = null)
    {
        var problems = new List<string>();

        // a rule set names the prompt's conditions, and holds at least one rule
        for (var i = 0; i < flow.RuleSets.Count; i++)
        {
            var set = flow.RuleSets[i];
            if (set.When.Count == 0)
                problems.Add($"ruleSets[{i}] has no \"when\": put its rules in \"rules\" instead");
            if (set.Rules.Count == 0 || set.Rules.Any(string.IsNullOrWhiteSpace))
                problems.Add($"ruleSets[{i}] needs \"rules\", none of them empty");
            Policy.PromptPolicy.CheckConditions(set.When, $"ruleSets[{i}]", problems);
        }

        if (!Slug().IsMatch(flow.Agent ?? ""))
            problems.Add("\"agent\" is missing or not a name: use lower case letters, digits, _ and -");
        else if (fileName is not null && !flow.Agent!.Equals(fileName, StringComparison.Ordinal))
            problems.Add($"\"agent\" is \"{flow.Agent}\" but the file is called {fileName}.flow.json: they must match");

        if (string.IsNullOrWhiteSpace(flow.Organization))
            problems.Add("\"organization\" is empty: say who the agent speaks for");
        if (string.IsNullOrWhiteSpace(flow.Persona.Name))
            problems.Add("\"persona.name\" is empty");

        ValidateFields(flow, problems);
        ValidateCompletion(flow, problems);
        ValidateQueries(flow, problems);
        ValidateSave(flow, problems);
        ValidateMessages(flow, problems);
        ValidateHandoffsShape(flow, problems);
        ValidateMenu(flow, problems);
        ValidateFollowUp(flow, problems);
        ValidateTypedAnswer(flow, problems);
        ValidateGreetingKnown(flow, problems);
        ValidateCallerName(flow, problems);
        ValidateClaims(flow, problems);
        ValidateLean(flow, problems);
        return problems;
    }

    // replyMode: "lean" or nothing; a lean flow has a prompt whose parts name only the lean conditions, and placeholders that can be filled
    private static void ValidateLean(Flow flow, List<string> problems)
    {
        if (!string.IsNullOrWhiteSpace(flow.ReplyMode) && !flow.IsLean)
            problems.Add($"replyMode \"{flow.ReplyMode}\" is not known: use \"{FlowLean.Mode}\" or leave it out (the settings' Agent:ReplyMode)");
        if (!flow.IsLean)
        {
            if (flow.Lean is not null)
                problems.Add("\"lean\" is only used with \"replyMode\": \"lean\"");
            return;
        }
        if (flow.Lean is not { Prompt.Count: > 0 } lean || lean.Prompt.All(p => p.Lines.Count == 0))
        {
            problems.Add("replyMode \"lean\" needs \"lean.prompt\" with at least one line");
            return;
        }
        if (lean.MaxRounds is < 1 or > 10)
            problems.Add("lean.maxRounds must be 1 to 10");
        foreach (var when in lean.MessagesWhen)
            if (!FlowLean.Conditions.Contains(when.TrimStart('!'), StringComparer.OrdinalIgnoreCase))
                problems.Add($"lean.messagesWhen: \"{when}\" is not a condition ({string.Join(", ", FlowLean.Conditions)}; \"!\" = must not hold)");
        var fetched = flow.Queries.SelectMany(q => q.OnVerified).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lean.Prompt.Count; i++)
        {
            foreach (var when in lean.Prompt[i].When)
                if (!FlowLean.Conditions.Contains(when.TrimStart('!'), StringComparer.OrdinalIgnoreCase))
                    problems.Add($"lean.prompt[{i}].when: \"{when}\" is not a condition ({string.Join(", ", FlowLean.Conditions)}; \"!\" = must not hold)");
            foreach (System.Text.RegularExpressions.Match m in LeanRows().Matches(string.Join("\n", lean.Prompt[i].Lines)))
                if (!fetched.Contains(m.Groups[1].Value))
                    problems.Add($"lean.prompt[{i}]: {m.Value} needs \"{m.Groups[1].Value}\" in the onVerified of a verifying query (it is not fetched otherwise)");
            foreach (var secret in CallContext.SecretNames)
                if (lean.Prompt[i].Lines.Any(line => line.Contains("{" + secret + "}", StringComparison.OrdinalIgnoreCase)))
                    problems.Add($"lean.prompt[{i}]: {{{secret}}} is a secret: it is never put into the prompt");
        }
        if (flow.Fields.Count > 0)
            problems.Add("replyMode \"lean\" collects no details: it has no fields");
        foreach (var query in flow.Queries.Where(q => !q.IsRecognition && !Slug().IsMatch(q.Name)))
            problems.Add($"query \"{query.Name}\": a lean flow offers each query as a tool, so its name must be lower case letters, digits and _");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\{(?:rows|count):([A-Za-z0-9_]+)\}")]
    private static partial System.Text.RegularExpressions.Regex LeanRows();

    // A slot (a template's argument with a kind of its own): one kind only, sensible values
    private static void ValidateSlot(string at, FlowQueryArg arg, List<string> problems)
    {
        var kinds = (arg.Choices.Count > 0 ? 1 : 0) + (arg.Min is not null || arg.Max is not null ? 1 : 0) + (arg.Words > 0 ? 1 : 0) + (arg.Since ? 1 : 0) + (arg.Names is null ? 0 : 1);
        if (kinds > 1)
            problems.Add($"{at}: the argument \"{arg.Name}\" has more than one of choices, min/max, words, since and names");
        if (arg.Kinds is not null && arg.Words == 0)
            problems.Add($"{at}: the argument \"{arg.Name}\": kinds is only for words");
        if (arg.Names is not null && arg.Like)
            problems.Add($"{at}: the argument \"{arg.Name}\": names are compared as they are, without like");
        if (kinds > 0 && !string.IsNullOrWhiteSpace(arg.Kind))
            problems.Add($"{at}: the argument \"{arg.Name}\" has a kind and a slot kind: use one");
        if (arg.Words is < 0 or > 12)
            problems.Add($"{at}: the argument \"{arg.Name}\": words must be 1 to 12");
        if (arg.Min is { } min && arg.Max is { } max && min > max)
            problems.Add($"{at}: the argument \"{arg.Name}\": min is above max");
        if (arg.Choices.Any(string.IsNullOrWhiteSpace) || arg.Choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != arg.Choices.Count)
            problems.Add($"{at}: the argument \"{arg.Name}\": its choices must be different and not empty");
        if (arg.Default is { Length: > 0 } fallback && arg.Choices.Count > 0 && !arg.Choices.Contains(fallback, StringComparer.OrdinalIgnoreCase))
            problems.Add($"{at}: the argument \"{arg.Name}\": its default \"{fallback}\" is not one of its choices");
    }

    // ratios, compare and named name columns, arguments and queries that exist
    private static void ValidateExtras(string at, FlowQuery query, Flow flow, List<string> problems)
    {
        foreach (var (name, ratio) in query.Ratios)
            if (!Key().IsMatch(name) || string.IsNullOrWhiteSpace(ratio.Part) || string.IsNullOrWhiteSpace(ratio.Of))
                problems.Add($"{at}: the ratio \"{name}\" needs a plain name, a part and an of (columns of the rows)");
        if (query.Compare is { } compare)
        {
            if (compare.Args.Count != 2 || compare.Args.Any(a => !query.Args.Any(x => x.Name.Equals(a, StringComparison.OrdinalIgnoreCase))))
                problems.Add($"{at}: compare.args must be two of the query's arguments");
            if (string.IsNullOrWhiteSpace(compare.Column))
                problems.Add($"{at}: compare.column is the column that names each row");
        }
        if (query.Split is { Length: > 0 } split
            && (flow.Queries.FirstOrDefault(q => q.Name.Equals(split, StringComparison.OrdinalIgnoreCase)) is not { Offer: false } companion
                || companion.Args.Any(a => !query.Args.Any(x => x.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase)))))
            problems.Add($"{at}: split \"{split}\" must be a query of the flow with \"offer\": false whose arguments are all arguments of this one");
        foreach (var list in query.Args.SelectMany(a => new[] { a.Names, a.Kinds }).Append(query.Nearest).OfType<string>())
            if (flow.Queries.FirstOrDefault(q => q.Name.Equals(list, StringComparison.OrdinalIgnoreCase)) is not { Args.Count: 0 })
                problems.Add($"{at}: the list of names \"{list}\" must be a query of the flow that takes no argument");
        if (query.Also is { } also && !query.Args.Any(a => a.Name.Equals(also, StringComparison.OrdinalIgnoreCase) && a.Names is not null))
            problems.Add($"{at}: also \"{also}\" must be an argument of the query with names");
        foreach (var (argument, list) in query.Named)
        {
            if (!query.Args.Any(a => a.Name.Equals(argument, StringComparison.OrdinalIgnoreCase)))
                problems.Add($"{at}: named \"{argument}\" is not an argument of the query");
            if (flow.Queries.FirstOrDefault(q => q.Name.Equals(list, StringComparison.OrdinalIgnoreCase)) is not { Args.Count: 0 })
                problems.Add($"{at}: named \"{list}\" must be a query of the flow that takes no argument");
        }
    }

    private static void ValidateFields(Flow flow, List<string> problems)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knowable = flow.Queries.SelectMany(q => q.Know.Keys).Concat(CallContext.Names).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var field in flow.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Prefill)))
            foreach (Match match in Placeholder().Matches(field.Prefill!))
                if (!knowable.Contains(match.Groups[1].Value))
                    problems.Add($"field \"{field.Name}\": prefill uses {{{match.Groups[1].Value}}}, which nothing finds (a \"know\" of a query of the flow, or {string.Join(", ", CallContext.Names)})");
        foreach (var field in flow.Fields)
        {
            if (!Key().IsMatch(field.Name ?? ""))
                problems.Add($"field \"{field.Name}\": the name must be lower case letters, digits and _, starting with a letter");
            else if (!seen.Add(field.Name!))
                problems.Add($"field \"{field.Name}\" is listed twice");
            if (string.IsNullOrWhiteSpace(field.Label))
                problems.Add($"field \"{field.Name}\" has no label");
            if (!Kinds.Contains(field.Kind ?? ""))
                problems.Add($"field \"{field.Name}\": kind \"{field.Kind}\" is not one of text, phone, email");
        }

        if (flow.Fields.Count > 0 && flow.RequiredFields.Count == 0)
            problems.Add("there are fields but none is required: mark at least one as required, or remove the fields");
    }

    private static void ValidateCompletion(Flow flow, List<string> problems)
    {
        if (flow.Fields.Count == 0)
            return;
        if (string.IsNullOrWhiteSpace(flow.Completion.Kind) || !Key().IsMatch(flow.Completion.Kind))
            problems.Add("\"completion.kind\" must be lower case letters, digits and _");
        if (string.IsNullOrWhiteSpace(flow.Completion.Label))
            problems.Add("\"completion.label\" is empty: say what the caller is asked for, as a phrase");

        var names = flow.Fields.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (where, text) in Phrases(flow).Where(p => p.Text is not null).Select(p => (p.Where, p.Text!)))
            foreach (Match match in Placeholder().Matches(text))
                if (!names.Contains(match.Groups[1].Value))
                    problems.Add($"{where} uses {{{match.Groups[1].Value}}}, which is not one of the flow's fields");
    }

    // What a {placeholder} of a saved row may name besides the flow's fields
    public static readonly IReadOnlyList<string> SaveValues = ["kind", "flow", "requestId", "now", "slot_start_utc", "slot_end_utc", "slot_zone", "slot_said", "sync_status", .. CallContext.Names];

    private static readonly HashSet<string> ArgKinds = new(StringComparer.OrdinalIgnoreCase) { "digits", "phone", "email", "text" };

    private static void ValidateQueries(Flow flow, List<string> problems)
    {
        var fields = flow.Fields.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remembered = flow.Queries.SelectMany(q => q.Remember.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = flow.Queries.SelectMany(q => q.Know.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in flow.Queries)
        {
            var at = $"query \"{query.Name}\"";
            if (!Key().IsMatch(query.Name ?? ""))
            {
                problems.Add($"{at}: the name must be lower case letters, digits and _, starting with a letter");
                continue;
            }
            if (!seen.Add(query.Name ?? ""))
                problems.Add($"{at} is listed twice");
            if (string.IsNullOrWhiteSpace(query.Describe))
                problems.Add($"{at} has no \"describe\": say what it finds, so the model knows when to use it");
            if (!SqlGuard.IsIdentifier(query.Connection))
                problems.Add($"{at}: the connection \"{query.Connection}\" is not a name");
            if (query.MaxRows < 1 || query.MaxRows > (query.Offer ? 50 : 300))
                problems.Add($"{at}: maxRows must be between 1 and 50");
            if (query.IsSystem)
            {
                // answered by the application: no sql, and nothing that belongs to a database lookup
                if (!SystemQueries.IsKnown(query.System))
                    problems.Add($"{at}: system \"{query.System}\" is not one the application answers (known: {SystemQueries.CheckSlot})");
                if (!string.IsNullOrWhiteSpace(query.Sql))
                    problems.Add($"{at}: a system query has no sql");
                if (query.Remember.Count > 0 || query.Know.Count > 0 || query.OnVerified.Count > 0)
                    problems.Add($"{at}: a system query cannot remember, know or fetch on verification");
                if (SystemQueries.IsKnown(query.System))
                    foreach (var needed in SystemQueries.CheckSlotArgs.Where(n => !query.Args.Any(a => string.Equals(a.Name, n, StringComparison.OrdinalIgnoreCase))))
                        problems.Add($"{at}: check_slot needs the argument \"{needed}\"");
            }
            else
                foreach (var problem in SqlGuard.CheckSelect(query.Sql))
                    problems.Add($"{at}: {problem}");

            var args = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, column) in query.Remember)
            {
                if (!Key().IsMatch(key))
                    problems.Add($"{at}: remember \"{key}\" needs a name of lower case letters, digits and _");
                if (!SqlGuard.IsIdentifier(column))
                    problems.Add($"{at}: remember \"{key}\" must name a column of the result (a plain name), not \"{column}\"");
                if (fields.Contains(key) || CallContext.Names.Contains(key, StringComparer.OrdinalIgnoreCase))
                    problems.Add($"{at}: remember \"{key}\" is already a detail of the flow or a call value");
            }
            foreach (var (key, argName) in query.Holds)
            {
                if (!Key().IsMatch(key))
                    problems.Add($"{at}: holds \"{key}\" needs a name of lower case letters, digits and _");
                if (!query.Args.Any(a => string.Equals(a.Name, argName, StringComparison.OrdinalIgnoreCase)))
                    problems.Add($"{at}: holds \"{key}\" must name an argument of this query, not \"{argName}\"");
                if (fields.Contains(key) || remembered.Contains(key) || known.Contains(key) || CallContext.Names.Contains(key, StringComparer.OrdinalIgnoreCase))
                    problems.Add($"{at}: holds \"{key}\" is already a detail of the flow, a remembered or known value or a call value");
            }
            if (query.Total is { } total && !SqlGuard.IsIdentifier(total))
                problems.Add($"{at}: total must name a column of the result (a plain name), not \"{total}\"");
            if (query.Groups is { } groups && (!SqlGuard.IsIdentifier(groups.Column) || string.IsNullOrWhiteSpace(groups.Value)))
                problems.Add($"{at}: groups needs a column (a plain name) and the value that marks a group row");
            if (query.Pages is { } pages)
            {
                bool IsArg(string? name) => query.Args.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
                if (!flow.Queries.Any(q => !ReferenceEquals(q, query) && string.Equals(q.Name, pages.List, StringComparison.OrdinalIgnoreCase)))
                    problems.Add($"{at}: pages.list must name another query of this flow, not \"{pages.List}\"");
                if (!SqlGuard.IsIdentifier(pages.Rank) || !SqlGuard.IsIdentifier(pages.Name))
                    problems.Add($"{at}: pages needs rank and name, the columns of the rank and of what is said");
                if (!IsArg(pages.From))
                    problems.Add($"{at}: pages.from must name an argument of this query, not \"{pages.From}\"");
                if (pages.Scope is { } scope && !IsArg(scope))
                    problems.Add($"{at}: pages.scope must name an argument of this query, not \"{scope}\"");
                if (pages.Count is { } count && !SqlGuard.IsIdentifier(count))
                    problems.Add($"{at}: pages.count must name a column (a plain name), not \"{count}\"");
            }
            if (query.Holds.Count > 0 && (query.Remember.Count > 0 || query.Know.Count > 0 || query.IsSystem))
                problems.Add($"{at}: only a plain lookup can hold a value (not a verifying, recognising or system query)");
            if (query.Remember.Count > 0 && query.MaxAttempts is < 1 or > 10)
                problems.Add($"{at}: maxAttempts must be between 1 and 10");
            if (!string.IsNullOrWhiteSpace(query.AttemptGroup) && !Key().IsMatch(query.AttemptGroup))
                problems.Add($"{at}: attemptGroup needs a name of lower case letters, digits and _");
            if (!string.IsNullOrWhiteSpace(query.Keyterms) && !SqlGuard.IsIdentifier(query.Keyterms))
                problems.Add($"{at}: keyterms must name a column of the result (a plain name), not \"{query.Keyterms}\"");
            if (query.OnVerified.Count > 0 && query.Remember.Count == 0)
                problems.Add($"{at}: onVerified belongs to a verifying query (one with \"remember\"): nothing is verified by this one");
            foreach (var name in query.OnVerified)
            {
                var target = flow.Queries.FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase));
                if (target is null)
                    problems.Add($"{at}: onVerified \"{name}\" is not a query of this flow");
                else if (ReferenceEquals(target, query) || target.Remember.Count > 0 || target.IsRecognition)
                    problems.Add($"{at}: onVerified \"{name}\" must be a plain lookup (not this query, a verifying one or one that recognises the caller)");
                else if (target.Args.Count > 0)
                    problems.Add($"{at}: onVerified \"{name}\" takes arguments: only a query that needs nothing from the caller can run by itself");
            }

            // a query that recognises the caller from the call: runs by itself, so nothing may be asked of the caller or the model
            foreach (var (key, column) in query.Know)
            {
                if (!Key().IsMatch(key))
                    problems.Add($"{at}: know \"{key}\" needs a name of lower case letters, digits and _");
                if (!SqlGuard.IsIdentifier(column))
                    problems.Add($"{at}: know \"{key}\" must name a column of the result (a plain name), not \"{column}\"");
                if (fields.Contains(key) || remembered.Contains(key) || CallContext.Names.Contains(key, StringComparer.OrdinalIgnoreCase))
                    problems.Add($"{at}: know \"{key}\" is already a detail of the flow, a remembered value or a call value: a recognised value must not look like a verified one");
            }
            if (!string.IsNullOrWhiteSpace(query.Realm) && !query.IsRecognition)
                problems.Add($"{at}: realm belongs to a query with \"know\" (it says which client database the number is checked in)");
            if (query.IsRecognition)
            {
                // a later query of the same realm can use what an earlier one found; the realms run at the same time, so never what another realm finds
                var otherRealm = flow.Queries.TakeWhile(q => !ReferenceEquals(q, query)).Where(q => q.IsRecognition && !string.Equals(q.Realm?.Trim() ?? "", query.Realm?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).SelectMany(q => q.Know.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var name in SqlGuard.Parameters(query.Sql ?? "").Where(otherRealm.Contains))
                    problems.Add($"{at}: @{name} is found by a query of another realm: the realms are checked at the same time, so only an earlier query of the same realm can give it");
                if (query.Args.Count > 0)
                    problems.Add($"{at}: a query with \"know\" runs by itself when the call starts, so it takes no arguments");
                if (query.Remember.Count > 0)
                    problems.Add($"{at}: a query cannot both recognise (\"know\") and verify (\"remember\"): knowing a number is not verifying the caller");
                // the call's own values, or what an EARLIER recognising query of the flow found (a user's id from the number, then that user's name from another database)
                var earlier = flow.Queries.TakeWhile(q => !ReferenceEquals(q, query)).Where(q => q.IsRecognition).SelectMany(q => q.Know.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var name in SqlGuard.Parameters(query.Sql ?? "").Where(n => !CallContext.Names.Contains(n, StringComparer.OrdinalIgnoreCase) && !earlier.Contains(n)))
                    problems.Add($"{at}: @{name} is not a call value ({string.Join(", ", CallContext.Names)}) or something an earlier query with \"know\" finds: a query with \"know\" can use only those");
            }

            foreach (var arg in query.Args)
            {
                if (!string.IsNullOrWhiteSpace(arg.Kind) && !ArgKinds.Contains(arg.Kind))
                    problems.Add($"{at}: the argument \"{arg.Name}\" has kind \"{arg.Kind}\": use digits, phone, email or text (or leave it out)");
                if (!Key().IsMatch(arg.Name ?? ""))
                    problems.Add($"{at}: the argument \"{arg.Name}\" needs a name of lower case letters, digits and _");
                else if (!args.Add(arg.Name ?? ""))
                    problems.Add($"{at}: the argument \"{arg.Name}\" is listed twice");
                if (string.IsNullOrWhiteSpace(arg.Describe))
                    problems.Add($"{at}: the argument \"{arg.Name}\" has no \"describe\"");
                ValidateSlot(at, arg, problems);
            }
            foreach (var arg in query.Args.Where(a => a.Words > 0))
            {
                for (var i = 1; i <= arg.Words; i++)
                    args.Add($"{arg.Name}_{i}");
                if (arg.Kinds is not null)
                    args.Add($"{arg.Name}_kinds");
            }

            if (query.IsSystem)
                continue;   // no sql: its arguments are the application's to read
            var used = SqlGuard.Parameters(query.Sql ?? "");
            foreach (var name in used)
                if (!args.Contains(name) && !fields.Contains(name) && !remembered.Contains(name) && !known.Contains(name) && !CallContext.Names.Contains(name, StringComparer.OrdinalIgnoreCase)
                    && !(query.Remember.Count > 0 && CallContext.SecretNames.Contains(name, StringComparer.OrdinalIgnoreCase)))   // the shared passcode: only a verifying query compares with it
                    problems.Add($"{at}: @{name} is not an argument, a detail of the flow ({string.Join(", ", fields)}), a value another query remembers or knows, or a call value ({string.Join(", ", CallContext.Names)}; {string.Join(", ", CallContext.SecretNames)} only in a verifying query)");
            foreach (var arg in query.Args.Where(a => a.Words == 0 && !used.Contains(a.Name ?? "", StringComparer.OrdinalIgnoreCase)))
                problems.Add($"{at}: the argument \"{arg.Name}\" is not used in the sql");
            foreach (var arg in query.Args.Where(a => a.Words > 0))
                for (var i = 1; i <= arg.Words; i++)
                    if (!used.Contains($"{arg.Name}_{i}", StringComparer.OrdinalIgnoreCase))
                        problems.Add($"{at}: the argument \"{arg.Name}\" takes {arg.Words} words, so the sql must use @{arg.Name}_{i}");
            foreach (var arg in query.Args.Where(a => a.Kinds is not null && !used.Contains($"{a.Name}_kinds", StringComparer.OrdinalIgnoreCase)))
                problems.Add($"{at}: the argument \"{arg.Name}\" has kinds, so the sql must use @{arg.Name}_kinds");
            ValidateExtras(at, query, flow, problems);
        }

        // a time that is booked needs both halves: the field only the system query sets, and the query that sets it
        var slotField = flow.Fields.Where(f => f.Slot).ToList();
        var checkSlot = flow.Queries.Any(q => q.IsSystem && SystemQueries.IsKnown(q.System));
        if (slotField.Count > 1)
            problems.Add("only one field can have \"slot\": true");
        if (slotField.Count > 0 && !checkSlot)
            problems.Add($"the field \"{slotField[0].Name}\" has \"slot\": true: the flow needs a query with \"system\": \"{SystemQueries.CheckSlot}\" to set it");
        if (checkSlot && slotField.Count == 0)
            problems.Add($"a query with \"system\": \"{SystemQueries.CheckSlot}\" needs a field with \"slot\": true to hold the time it accepts");

        // what the caller hears once the time is on the calendar: the one phrase allowed to say "scheduled" (the claim guard is not asked about it: the application says it only after the
        // calendar accepted the event), so its placeholders are checked here
        var scheduled = flow.Completion.ClosingScheduled;
        if (slotField.Count > 0 && string.IsNullOrWhiteSpace(scheduled))
            problems.Add("completion.closingScheduled is needed when a field has \"slot\": true: what the caller hears once the time is on the calendar (use {" + slotField[0].Name + "} for the time)");
        else if (slotField.Count == 0 && !string.IsNullOrWhiteSpace(scheduled))
            problems.Add("completion.closingScheduled needs a field with \"slot\": true");
        foreach (Match match in Placeholder().Matches(scheduled ?? ""))
            if (!fields.Contains(match.Groups[1].Value))
                problems.Add($"completion.closingScheduled uses {{{match.Groups[1].Value}}}, which is not a field of the flow");
        foreach (Match match in Placeholder().Matches(flow.Completion.ReadBack ?? ""))
            if (!fields.Contains(match.Groups[1].Value))
                problems.Add($"completion.readBack uses {{{match.Groups[1].Value}}}, which is not a field of the flow");
    }

    private static void ValidateSave(Flow flow, List<string> problems)
    {
        if (flow.Completion.Save is not { } save)
            return;
        if (flow.Fields.Count == 0)
        {
            problems.Add("completion.save needs fields: there is no request to save");
            return;
        }
        if (!SqlGuard.IsIdentifier(save.Connection))
            problems.Add($"completion.save: the connection \"{save.Connection}\" is not a name");
        if (!SqlGuard.IsTableName(save.Table))
            problems.Add($"completion.save: the table \"{save.Table}\" must be a plain name: a table, or a schema and a table");
        if (save.Columns.Count == 0)
            problems.Add("completion.save has no columns");

        // what the call's queries know or remember (a recognised user's id) can be saved too: empty when the call did not find it
        var allowed = flow.Fields.Select(f => f.Name).Concat(SaveValues).Concat(flow.Queries.SelectMany(q => q.Know.Keys.Concat(q.Remember.Keys))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, value) in save.Columns)
        {
            if (!SqlGuard.IsIdentifier(column))
                problems.Add($"completion.save: the column \"{column}\" must be a plain name");
            foreach (Match match in Placeholder().Matches(value ?? ""))
                if (!allowed.Contains(match.Groups[1].Value))
                    problems.Add($"completion.save: column \"{column}\" uses {{{match.Groups[1].Value}}}, which is not a field of the flow, one of {string.Join(", ", SaveValues)} or a value a query of the flow knows or remembers");
        }
    }

    private static void ValidateMessages(Flow flow, List<string> problems)
    {
        foreach (var key in flow.Messages.Keys.Where(k => !Flow.MessageKeys.ContainsKey(k)))
            problems.Add($"messages.{key} is not a known message (known: {string.Join(", ", Flow.MessageKeys.Keys)})");
    }

    private static void ValidateHandoffsShape(Flow flow, List<string> problems)
    {
        foreach (var handoff in flow.Handoffs)
        {
            if (!Slug().IsMatch(handoff.To ?? ""))
                problems.Add($"a hand-off has no valid \"to\" (\"{handoff.To}\")");
            else if (handoff.To == flow.Agent)
                problems.Add($"a hand-off leads to the flow itself (\"{handoff.To}\")");
            if (string.IsNullOrWhiteSpace(handoff.When))
                problems.Add($"hand-off to \"{handoff.To}\" has no \"when\": say in words when to hand over");
            foreach (var key in handoff.Carry)
                if (!flow.Fields.Any(f => f.Name.Equals(key, StringComparison.OrdinalIgnoreCase)))
                    problems.Add($"hand-off to \"{handoff.To}\" carries \"{key}\", which is not a field of this flow");
        }

        var duplicates = flow.Handoffs.GroupBy(h => h.To).Where(g => g.Count() > 1).Select(g => g.Key);
        foreach (var target in duplicates)
            problems.Add($"there are two hand-offs to \"{target}\"");
    }

    // The greetings for a recognised caller can only use what the flow's recognising queries find ("know")
    private static void ValidateGreetingKnown(Flow flow, List<string> problems)
    {
        if (flow.Persona.GreetingKnown.Count == 0)
            return;
        var known = flow.Queries.SelectMany(q => q.Know.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (known.Count == 0)
            problems.Add("persona.greetingKnown needs a query with \"know\": nothing is ever recognised without one");
        for (var i = 0; i < flow.Persona.GreetingKnown.Count; i++)
        {
            var text = flow.Persona.GreetingKnown[i];
            if (string.IsNullOrWhiteSpace(text))
            {
                problems.Add($"persona.greetingKnown[{i}] is empty");
                continue;
            }
            foreach (Match match in Placeholder().Matches(text))
                if (!known.Contains(match.Groups[1].Value))
                    problems.Add($"persona.greetingKnown[{i}] uses {{{match.Groups[1].Value}}}, which no query of the flow finds (known: {string.Join(", ", known)})");
        }
    }

    // The caller's name can only use what the flow's recognising queries find ("know")
    private static void ValidateCallerName(Flow flow, List<string> problems)
    {
        var known = flow.Queries.SelectMany(q => q.Know.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < flow.Persona.CallerName.Count; i++)
        {
            var text = flow.Persona.CallerName[i];
            if (string.IsNullOrWhiteSpace(text))
            {
                problems.Add($"persona.callerName[{i}] is empty");
                continue;
            }
            foreach (Match match in Placeholder().Matches(text))
                if (!known.Contains(match.Groups[1].Value))
                    problems.Add($"persona.callerName[{i}] uses {{{match.Groups[1].Value}}}, which no query of the flow finds (known: {string.Join(", ", known)})");
        }
    }

    private static void ValidateMenu(Flow flow, List<string> problems)
    {
        if (flow.Menu is not { } menu)
            return;
        if (string.IsNullOrWhiteSpace(menu.Say))
            problems.Add("menu.say is empty: it is the menu as the caller hears it");
        if (menu.Options.Count == 0)
            problems.Add("menu.options is empty");

        // # is reserved: it ends an entry of keys
        bool IsMenuKey(string? key) => key is { Length: 1 } && (char.IsAsciiDigit(key[0]) || key[0] == '*');
        if (!string.IsNullOrEmpty(menu.RepeatKey) && !IsMenuKey(menu.RepeatKey))
            problems.Add($"menu.repeatKey \"{menu.RepeatKey}\" must be one key, 0-9 or * (# ends an entry, so it cannot be used)");

        var knowable = flow.Queries.SelectMany(q => q.Know.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < menu.SayFor.Count; i++)
        {
            var variant = menu.SayFor[i];
            if (string.IsNullOrWhiteSpace(variant.Say))
                problems.Add($"menu.sayFor[{i}] has no \"say\"");
            if (variant.Known.Count == 0)
                problems.Add($"menu.sayFor[{i}] has no \"known\": name the values (\"know\" keys) the caller must be known by");
            foreach (var name in variant.Known.Where(n => !knowable.Contains(n)))
                problems.Add($"menu.sayFor[{i}]: \"{name}\" is not something the call knows (a \"know\" key of a query)");
        }

        var seen = new HashSet<string>();
        foreach (var option in menu.Options)
        {
            var at = $"menu option \"{option.Key}\"";
            if (!string.IsNullOrWhiteSpace(option.KnownBy) && !knowable.Contains(option.KnownBy))
                problems.Add($"{at}: knownBy \"{option.KnownBy}\" is not something the call knows (a \"know\" key of a query)");
            if (!IsMenuKey(option.Key))
                problems.Add($"{at}: the key must be one key, 0-9 or * (# ends an entry, so it cannot be used)");
            else if (!seen.Add(option.Key))
                problems.Add($"{at}: the key is used twice");
            else if (option.Key == menu.RepeatKey)
                problems.Add($"{at}: the key is also the repeat key");
            if (string.IsNullOrWhiteSpace(option.Label))
                problems.Add($"{at} has no \"label\": say in a few words what the key does");
            if (!string.IsNullOrWhiteSpace(option.SayKnown))
            {
                if (string.IsNullOrWhiteSpace(option.Say))
                    problems.Add($"{at} has a \"sayKnown\" but no \"say\" (the line for everyone else)");
                foreach (var column in Knowledge.TextTemplate.Columns(option.SayKnown))
                    if (!flow.Queries.Any(q => q.Know.ContainsKey(column)))
                        problems.Add($"{at}: sayKnown {{{column}}} is not something the call knows (a \"know\" key of a query)");
            }
            if (string.IsNullOrWhiteSpace(option.Flow) && string.IsNullOrWhiteSpace(option.Ask) && string.IsNullOrWhiteSpace(option.Say))
                problems.Add($"{at} does nothing: give it a \"flow\", an \"ask\" or a \"say\"");
            if (!string.IsNullOrWhiteSpace(option.Ask) && !string.IsNullOrWhiteSpace(option.Say))
                problems.Add($"{at} has both \"ask\" and \"say\": after an \"ask\" the model speaks, so use one of them");
            if (!string.IsNullOrWhiteSpace(option.Transfer))
            {
                if (!Slug().IsMatch(option.Transfer))
                    problems.Add($"{at}: transfer \"{option.Transfer}\" is not a name (a name from Agent:Transfers, never a phone number)");
                if (string.IsNullOrWhiteSpace(option.Say))
                    problems.Add($"{at} transfers the call with nothing to say first: add a \"say\" (what the caller hears while it is passed on)");
                if (!string.IsNullOrWhiteSpace(option.Flow) || !string.IsNullOrWhiteSpace(option.Ask))
                    problems.Add($"{at} has a \"transfer\" together with a \"flow\" or an \"ask\": a transfer only passes the call on");
            }
            if (!string.IsNullOrWhiteSpace(option.Flow))
            {
                if (!Slug().IsMatch(option.Flow))
                    problems.Add($"{at}: \"{option.Flow}\" is not a flow name");
                else if (option.Flow == flow.Agent)
                    problems.Add($"{at} leads to the flow itself");
                if (string.IsNullOrWhiteSpace(option.Ask) && string.IsNullOrWhiteSpace(option.Say))
                    problems.Add($"{at} switches to \"{option.Flow}\" with nothing to say after it: add an \"ask\" (the model answers) or a \"say\"");
            }
        }
    }

    private static void ValidateFollowUp(Flow flow, List<string> problems)
    {
        if (flow.FollowUp is not { } followUp)
            return;
        if (followUp.Lines.Count == 0 || followUp.Lines.Any(l => string.IsNullOrWhiteSpace(l) || !l.Trim().EndsWith('?')))
            problems.Add("followUp.lines must be one or more questions (each ends with a question mark)");
        if (!string.IsNullOrWhiteSpace(followUp.When) && !flow.Queries.Any(q => q.Remember.ContainsKey(followUp.When)))
            problems.Add($"followUp.when \"{followUp.When}\" is not something a verifying query of the flow remembers");
    }

    // typedAnswer: the query verifies (remembers something), has the argument, and the line only uses what can exist
    private static void ValidateTypedAnswer(Flow flow, List<string> problems)
    {
        if (flow.TypedAnswer is not { } typed)
            return;
        var query = flow.Queries.FirstOrDefault(q => q.Name.Equals(typed.Query, StringComparison.OrdinalIgnoreCase));
        if (query is null || query.Remember.Count == 0)
            problems.Add($"typedAnswer.query \"{typed.Query}\" must be one of the flow's verifying queries (one with \"remember\")");
        else if (!query.Args.Any(a => a.Name.Equals(typed.Argument, StringComparison.OrdinalIgnoreCase)))
            problems.Add($"typedAnswer.argument \"{typed.Argument}\" is not an argument of the query \"{query.Name}\"");
        if (string.IsNullOrWhiteSpace(typed.Say))
            problems.Add("typedAnswer.say is empty: it is what the caller hears when the entry verifies them");
        else
            foreach (var column in Knowledge.TextTemplate.Columns(typed.Say))
            {
                var name = column.Split(':', 2)[0].Trim();
                var dot = name.IndexOf('.');
                if (dot > 0)
                {
                    var from = flow.Queries.FirstOrDefault(q => q.Name.Equals(name[..dot], StringComparison.OrdinalIgnoreCase));
                    if (from is null)
                        problems.Add($"typedAnswer.say: {{{column}}} names a query that is not in the flow");
                    else if (query is not null && !query.OnVerified.Contains(from.Name, StringComparer.OrdinalIgnoreCase))
                        problems.Add($"typedAnswer.say: {{{column}}} needs \"{from.Name}\" in the onVerified of \"{query.Name}\" (it is not fetched otherwise)");
                }
                else if (!flow.Queries.Any(q => q.Know.ContainsKey(name) || q.Remember.ContainsKey(name)))
                    problems.Add($"typedAnswer.say: {{{column}}} is not something the call knows or remembers");
            }
    }

    // The fixed phrases a flow can make the agent say, with where each one is written (for the message)
    public static IEnumerable<(string Where, string? Text)> Phrases(Flow flow)
    {
        yield return ("persona.greeting", flow.Persona.Greeting);
        for (var i = 0; i < flow.Persona.GreetingKnown.Count; i++)
            yield return ($"persona.greetingKnown[{i}]", flow.Persona.GreetingKnown[i]);
        yield return ("persona.goodbye", flow.Persona.Goodbye);
        yield return ("persona.fallback", flow.Persona.Fallback);
        yield return ("typedAnswer.say", flow.TypedAnswer?.Say);
        for (var i = 0; i < (flow.FollowUp?.Lines.Count ?? 0); i++)
            yield return ($"followUp.lines[{i}]", flow.FollowUp!.Lines[i]);
        yield return ("completion.say", flow.Completion.Say);
        yield return ("completion.readBackLead", flow.Completion.ReadBackLead);
        yield return ("completion.readBackClose", flow.Completion.ReadBackClose);
        yield return ("completion.closing", flow.Completion.Closing);
        yield return ("limits.passedOnLine", flow.Limits.PassedOnLine);
        yield return ("limits.neutralLine", flow.Limits.NeutralLine);
        foreach (var (key, text) in flow.Messages)
            yield return ($"messages.{key}", text);
        foreach (var handoff in flow.Handoffs)
            yield return ($"the hand-off to \"{handoff.To}\" (say)", handoff.Say);
        if (flow.Menu is { } menu)
        {
            yield return ("menu.say", menu.Say);
            for (var i = 0; i < menu.SayFor.Count; i++)
                yield return ($"menu.sayFor[{i}]", menu.SayFor[i].Say);
            yield return ("menu.notOnMenu", menu.NotOnMenu);
            foreach (var option in menu.Options)
            {
                yield return ($"menu option \"{option.Key}\" (say)", option.Say);
                yield return ($"menu option \"{option.Key}\" (sayKnown)", option.SayKnown);
            }
        }
    }

    private static void ValidateClaims(Flow flow, List<string> problems)
    {
        ClaimGuard guard;
        try
        {
            guard = new ClaimGuard(flow.Limits);
        }
        catch (ArgumentException ex)
        {
            problems.Add($"limits.forbiddenClaims has an invalid regular expression: {ex.Message}");
            return;
        }

        foreach (var (where, text) in Phrases(flow))
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;
            // a placeholder stands for something the caller said, so test with a plain stand-in
            var sample = Placeholder().Replace(text, "something");
            foreach (var sentence in sample.Split(['.', '!', '?', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var verdict = guard.Check(sentence + ".", requestPassedOn: false);
                if (verdict.Replaced)
                    problems.Add($"{where} {Policy.Policy.Current.Guard.Refusal} (\"{verdict.Matched}\")");
            }
        }
    }

    // Problems that need the other flows: hand-offs to flows that exist, carried fields that exist in both
    public static List<string> ValidateLinks(Flow flow, IReadOnlyDictionary<string, Flow> all)
    {
        var problems = new List<string>();
        foreach (var handoff in flow.Handoffs)
        {
            if (!all.TryGetValue(handoff.To, out var target))
            {
                problems.Add($"hand-off to \"{handoff.To}\": there is no valid flow with that name");
                continue;
            }
            foreach (var key in handoff.Carry.Where(k => flow.Fields.Any(f => f.Name.Equals(k, StringComparison.OrdinalIgnoreCase))))
                if (!target.Fields.Any(f => f.Name.Equals(key, StringComparison.OrdinalIgnoreCase)))
                    problems.Add($"hand-off to \"{handoff.To}\" carries \"{key}\", but \"{handoff.To}\" has no such field");
        }
        foreach (var option in flow.Menu?.Options.Where(o => !string.IsNullOrWhiteSpace(o.Flow)) ?? [])
            if (!all.ContainsKey(option.Flow!))
                problems.Add($"menu option \"{option.Key}\": there is no valid flow called \"{option.Flow}\"");
        return problems;
    }
}
