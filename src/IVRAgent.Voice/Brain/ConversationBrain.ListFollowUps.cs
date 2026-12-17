using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// The caller's answer to a list the agent has just given, looked up by the SYSTEM before the model is asked (see ListFollowUps for how it is recognised; the flow's
// "groups" and "pages" settings say which lookups take part): a group picked from the ones a list offered, or "more" of a ranked list. The lookup and its result go into
// the model's request as if the model had asked for them (RunForModelAsync, as for a picked time).
public sealed partial class ConversationBrain
{
    // A group picked from the ones the last list offered (null: none was offered, or the caller picked none clearly)
    private async Task<PickedOutcome?> TryPickedGroupAsync(BrainTools.OfferedGroups? offered, BrainReply reply, CancellationToken ct)
    {
        if (offered is null || offered.Query.Groups is not { } marker)
            return null;
        BrainTools tools;
        BrainTools.LookupPlan plan;
        LookupRequest request;
        ListFollowUps.Pick pick;
        lock (_gate)
        {
            tools = _tools;
            if (LatestSpokenWords() is not { } said)
                return null;
            var arguments = offered.Query.Args.Select(a => a.Name).ToList();
            if (ListFollowUps.PickGroup(said, offered.Rows, arguments, marker) is not { } picked)
                return null;
            pick = picked;
            // the filters it ran with (those that narrowed: a default that matches everything is left out), and the picked group
            var args = offered.Values.Where(v => arguments.Contains(v.Key, StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v.Value))
                .ToDictionary(v => v.Key, v => v.Value!, StringComparer.OrdinalIgnoreCase);
            args[pick.Argument] = pick.Value;
            request = new LookupRequest(offered.Query.Name, args);
            plan = tools.PrepareLookup(request);
        }
        if (!plan.Runs)
            return null;
        return await RunForModelAsync(tools, plan, request, reply, $"the caller picked one of the offered groups ({pick.Argument})",
            Policy.Policy.Current.Text("groupPicked", ("pick", $"{pick.Argument} {pick.Value}")), "the caller's pick, looked up by the system", null, ct);
    }

    // "More" of the ranked list the agent was just saying (null: not a request for more, or no list of a paging lookup was being said)
    private async Task<PickedOutcome?> TryMorePagedAsync(BrainReply reply, CancellationToken ct)
    {
        BrainTools tools;
        BrainTools.LookupPlan plan;
        LookupRequest request;
        ListFollowUps.Batch batch;
        lock (_gate)
        {
            tools = _tools;
            var pagers = _flow.Queries.Where(q => q.Pages is not null).ToList();
            if (pagers.Count == 0 || LatestSpokenWords() is not { } said)
                return null;
            var lastAgent = _history.Take(_history.Count - 1).LastOrDefault(m => m.Role == "assistant" && !string.IsNullOrWhiteSpace(m.Content))?.Content ?? "";
            var listNames = pagers.SelectMany(p => new[] { p.Name, p.Pages!.List }).ToList();
            var otherTopics = ListFollowUps.TopicWords(_flow.Queries.Select(q => q.Name).Except(listNames, StringComparer.OrdinalIgnoreCase), listNames);
            if (!ListFollowUps.IsMoreRequest(said, lastAgent, otherTopics))
                return null;

            // the list the agent's last words were saying: the one with the most of its rows named in them (its own earlier batches count too)
            var best = pagers.Select(p => (Pager: p, Batch: ListFollowUps.NextBatch(lastAgent, [.. _lookups.RowsOf(p.Pages!.List), .. _lookups.RowsOf(p.Name)], p.Pages!)))
                .Where(x => x.Batch is not null).OrderByDescending(x => x.Batch!.Found).FirstOrDefault();
            if (best.Batch is null)
                return null;
            batch = best.Batch;
            var pages = best.Pager.Pages!;
            var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [pages.From] = batch.FromRank.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (pages.Scope is { } scope && batch.Scope is { } value)
                args[scope] = value;
            request = new LookupRequest(best.Pager.Name, args);
            plan = tools.PrepareLookup(request);
        }
        if (!plan.Runs)
            return null;
        var first = batch.FromRank.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return await RunForModelAsync(tools, plan, request, reply, $"the caller asked for more of the list just said (from rank {first})",
            Policy.Policy.Current.Text("morePaged", ("first", first)), "the caller's 'more', looked up by the system", null, ct);
    }

    // "More" when no ranked list was being said: a note for the model with its own last answer, so it gives the next step instead of saying it again. Seen live
    // 2026-11-18: after "There are 706 tests ... want the levels?", "more" got the same sentence again in about one call in four. Null when the caller did not ask for more.
    private ChatMessage? MoreNote()
    {
        lock (_gate)
        {
            if (LatestSpokenWords() is not { } said)
                return null;
            var lastAgent = _history.Take(_history.Count - 1).LastOrDefault(m => m.Role == "assistant" && !string.IsNullOrWhiteSpace(m.Content))?.Content;
            if (string.IsNullOrWhiteSpace(lastAgent) || !ListFollowUps.IsMoreRequest(said, lastAgent))
                return null;
            return ChatMessage.System(Policy.Policy.Current.Text("moreAsked", ("last", lastAgent.Trim()), ("offer", ListFollowUps.LastSentence(lastAgent).Trim())));
        }
    }

    // The caller's latest words, when the latest message is theirs and spoken (not keys typed on the keypad). Under the lock.
    private string? LatestSpokenWords() =>
        _history.Count > 0 && _history[^1] is { Role: "user" } latest && !KeypadText.IsTyped(latest.Content) ? latest.Content : null;
}
