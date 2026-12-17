using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Knowledge;

namespace IVRAgent.Voice.Brain;

// The system prompt for one reply. The WORDS are data (Data/policy.json, "prompt"): this decides which conditions hold for this flow and
// this moment, works out the values the text refers to, and supplies the blocks only the code knows (the flow's knowledge, its details,
// its capabilities, what the call has learned). It holds no sentence of its own and no business: another policy, another prompt.
// Rebuilt for every reply, so what the caller already told it is always in front of it.
public static class PromptBuilder
{
    // structured: the brain's "structured" reply mode (one function, "reply", answers every turn); false: the "tools" mode
    // lookups: the model may use the flow's queries; remembered: what this call's lookups verified; known: what the call's number
    // told (on file, NOT verified); lookedUp: the rows this call's lookups have already answered (kept in front of the model for the rest of the call)
    // policy: the wording to use (null: the one in use, Policy.Current)
    public static string Build(Flow flow, CallMemory memory, bool structured = false, bool lookups = true, IReadOnlyDictionary<string, string>? remembered = null,
        Policy.Policy? policy = null, IReadOnlyDictionary<string, string>? known = null, IReadOnlyList<LookupState.LookedUp>? lookedUp = null, string? today = null,
        IReadOnlyDictionary<string, string>? held = null, IReadOnlyList<string>? notShown = null)
    {
        policy ??= Policy.Policy.Current;
        var formats = policy.Prompt.Formats;
        var hasFields = flow.Fields.Count > 0;
        var hasLookups = lookups && flow.Queries.Any(q => !q.IsRecognition);

        var state = new HashSet<string>(StringComparer.Ordinal) { structured ? "structured" : "tools" };
        if (hasFields) state.Add("hasFields");
        if (memory.ConfirmBefore) state.Add("confirmBefore");
        if (flow.Handoffs.Count > 0) state.Add("hasHandoffs");
        if (hasLookups) state.Add("hasLookups");
        if (hasLookups && flow.Queries.Any(q => q.Remember.Count > 0)) state.Add("hasVerifying");
        if (remembered is { Count: > 0 }) state.Add("hasRemembered");
        if (known is { Count: > 0 }) state.Add("hasKnown");
        if (lookedUp is { Count: > 0 }) state.Add("hasLookedUp");
        if (held is { Count: > 0 }) state.Add("hasHeld");
        if (notShown is { Count: > 0 }) state.Add("hasNotShown");
        // a verifying lookup this call can still run (not yet verified, and not one that needs a number on file the call does not have)
        if (hasLookups && flow.Queries.Any(q => q.Remember.Count > 0 && !LookupState.Verified(q, remembered) && !LookupState.NeedsUnknown(flow, q, known))) state.Add("canVerify");
        if (flow.Menu is { Options.Count: > 0 }) state.Add("hasMenu");
        if (flow.TakesMessages) state.Add("takesMessages");
        if (flow.Fields.Any(f => f.Slot)) state.Add("hasSlot");

        var label = flow.Completion.Label;
        string Item(string format, params (string, string?)[] cells) => TextTemplate.Render(format, cells.ToDictionary(c => c.Item1, c => c.Item2, StringComparer.OrdinalIgnoreCase));
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["persona"] = flow.Persona.Name,
            ["role"] = string.IsNullOrWhiteSpace(flow.Persona.Role) ? policy.Default("role") : flow.Persona.Role,
            ["organization"] = flow.Organization,
            ["label"] = label,
            ["labelUpper"] = label.ToUpperInvariant(),
            ["readBack"] = memory.ConfirmBefore ? formats["readBack"] : "",
            ["handoffs"] = string.Join("; ", flow.Handoffs.Select(h => Item(formats["handoffItem"], ("to", h.To), ("when", h.When.Trim().TrimEnd('.'))))),
            ["keypad"] = KeypadText.Marker,   // how a typed entry starts in the conversation (the policy line cannot hold it: [ ] is an optional part there)
            ["known"] = string.Join("; ", (known ?? new Dictionary<string, string>()).Select(r => Item(formats["rememberedItem"], ("key", r.Key), ("value", r.Value)))),
            ["remembered"] = string.Join("; ", (remembered ?? new Dictionary<string, string>()).Select(r => Item(formats["rememberedItem"], ("key", r.Key), ("value", r.Value)))),
            ["lookedUp"] = string.Join("; ", (lookedUp ?? []).Select(l => Item(formats["rememberedItem"], ("key", l.Name), ("value", l.PromptRows)))),
            ["notShown"] = string.Join(", ", notShown ?? []),
            ["held"] = string.Join("; ", (held ?? new Dictionary<string, string>()).Select(r => Item(formats["rememberedItem"], ("key", r.Key), ("value", r.Value)))),
            // the bare value(s) in hand ("3632"): a small model binds "that one" to a literal value it reads in the sentence, not to "key = value" (replays of the
            // key 4 call: 14 of 14 with the bare number against 0 of 6 with "quote_in_hand = 3632" in the same words)
            ["heldValue"] = string.Join(" or ", (held ?? new Dictionary<string, string>()).Values),
        };

        IReadOnlyList<string> Items(IEnumerable<string> texts) =>
            texts.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => Item(formats["itemLine"], ("text", t.Trim()))).ToList();

        var inserts = new Dictionary<string, IReadOnlyList<string>>
        {
            ["can"] = Items(flow.Capabilities.Can),
            ["cannot"] = Items(flow.Capabilities.Cannot),
            // the flow's rules, then those of its rule sets whose conditions hold now (the passcode rules before the verification, the answering rules after it)
            ["rules"] = Items(flow.Rules.Concat(flow.RuleSets.Where(s => Policy.PromptPolicy.Holds(s.When, state)).SelectMany(s => s.Rules))),
            // a lookup whose answer is already in the prompt (fetched at the verification, or asked before) is no longer offered: the model answers from the rows instead of asking for it
            // again, which cost a whole second request (about 1.3 s of silence) on every question of the live calls
            // nor is a verifying lookup once it has verified the caller
            ["queries"] = flow.Queries.Where(q => !q.IsRecognition && !LookupState.Holds(lookedUp ?? [], q) && !LookupState.Verified(q, remembered) && !LookupState.CannotRun(flow, q, known, remembered)).Select(q => Item(formats["queryLine"], ("name", q.Name), ("describe", q.Describe.Trim().TrimEnd('.')))).ToList(),
            ["knowledge"] = [flow.Knowledge.Trim()],
            ["fields"] = flow.Fields.Select(f => Item(formats["fieldLine"], ("name", f.Name), ("label", f.Label),
                ("required", f.Required ? formats["requiredWord"] : formats["optionalWord"]), ("describe", f.Describe?.Trim()),
                // a detail the call already has is said so where the model reads the list: seen live, it asked again for the number on file, the name and the company
                ("known", memory.Known.ContainsKey(f.Name) ? formats.GetValueOrDefault("knownWord") : null), ("hint", memory.Known.ContainsKey(f.Name) ? null : f.Hint?.Trim()))).ToList(),
            // the call's state, and (a flow that books a time, with a calendar to ask) what day it is and that the time is the application's to accept
            ["state"] = [hasFields ? memory.StateSummary() : formats["stateEmpty"], .. string.IsNullOrWhiteSpace(today) ? Array.Empty<string>() : new[] { today }],
            ["menu"] = flow.Menu is null ? [] : [.. flow.Menu.Options.Select(o => Item(formats["menuItem"], ("key", o.Key), ("label", o.Label))),
                .. string.IsNullOrEmpty(flow.Menu.RepeatKey) ? [] : new[] { Item(formats["menuRepeatItem"], ("key", flow.Menu.RepeatKey)) }],
        };

        return policy.Prompt.Render(state, values, inserts);
    }
}
