using System.Text.Json;
using System.Text.Json.Nodes;
using IVRAgent.Application.Calendar;
using IVRAgent.Voice.Phone;
using IVRAgent.Voice.Flows;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Brain;

// The time of a meeting: the system lookup check_slot, what the application answers, and the time it accepted. Part of BrainTools (BrainTools.cs).
public sealed partial class BrainTools
{
    // check_slot: the day and the time the model understood (and, when it has them, the caller's own words for it). Nothing here decides anything: the answer is the application's.
    private LookupPlan PrepareSystem(FlowQuery query, LookupRequest request)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        var calendar = _scheduler is { Available: true };   // without one only the caller's words can be kept: that is what is asked for then
        var hasTime = request.Args.TryGetValue("time", out var timeGiven) && !string.IsNullOrWhiteSpace(timeGiven);
        foreach (var arg in query.Args)
        {
            var value = request.Args.TryGetValue(arg.Name, out var given) && !string.IsNullOrWhiteSpace(given) ? given.Trim() : null;
            var words = arg.Name.Equals("said", StringComparison.OrdinalIgnoreCase);
            // with a calendar: a time needs its day; with no time at all (a part of the day, "whenever") nothing is needed, free times are offered. Without one: the caller's words.
            var needed = calendar ? hasTime && arg.Name.Equals("day", StringComparison.OrdinalIgnoreCase) : words;
            // the caller's own words must be words the caller said (a made-up phrase is dropped: the time still counts)
            if (value is not null && words && _callerWords is not null && !Grounding.Check(new FlowField { Name = arg.Name, Label = arg.Describe, Kind = "text" }, value, _callerWords()).Ok)
                value = null;
            if (value is not null)
                values[arg.Name] = value;
            else if (needed)
                missing.Add(T("lookupMissingItem", ("name", arg.Name), ("describe", arg.Describe.Trim().TrimEnd('.'))));
        }
        if (missing.Count > 0)
            return new LookupPlan(null, values, Json(new { ok = false, missing, instruction = T("lookupMissingArgument", ("missing", string.Join(" and ", missing))) }),
                $"lookup {query.Name} needs {string.Join(", ", query.Args.Where(a => !values.ContainsKey(a.Name) && (calendar ? a.Name.Equals("day", StringComparison.OrdinalIgnoreCase) : a.Name.Equals("said", StringComparison.OrdinalIgnoreCase))).Select(a => a.Name))}", query, AsksCaller: true);
        return new LookupPlan(null, values, null, $"lookup {query.Name}", query, System: true);
    }

    // What the application says about a day and time: accepted (and set), or why not and the nearest free times, or that the calendar cannot be asked. The answer is kept for
    // ApplyLookupEffects, which the brain calls under its lock.
    private async Task<(string ResultJson, string LogLine)> RunSystemAsync(LookupPlan plan, CancellationToken ct)
    {
        var said = plan.Values.GetValueOrDefault("said");
        if (_scheduler is null)
            return (Json(new { ok = false, unavailable = true, instruction = T("slotUnavailable") }), $"lookup {plan.Source!.Name} refused: no calendar");
        var day = plan.Values.GetValueOrDefault("day");
        var time = plan.Values.GetValueOrDefault("time");
        var part = plan.Values.GetValueOrDefault("part");
        var words = (_latestCallerWords ?? _callerWords)?.Invoke();   // what the caller said last: the model's day and time are compared with it

        // a day of the week the caller named that the day sent is not ("Thursday" sent as Tuesday 3 November): refused with the right date, the calendar is not asked
        if (DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var asked)
            && SpokenTime.Weekday(words) is { } named && asked.DayOfWeek != named && DateOf(named) is { } right)
            return (Json(new { ok = false, wrong_day = true, instruction = T("slotWrongDay", ("named", named.ToString()), ("day", day!), ("right", right)) }),
                $"lookup {plan.Source!.Name} refused: the caller named {named}, the day sent is a {asked.DayOfWeek}");

        // the caller named an hour ("fourteen", "around eleven") but the model sent none: the hour is read from their words (it is read back before the save)
        var heardNote = "";
        if (string.IsNullOrWhiteSpace(time) && day is not null && (SpokenTime.Read(words, part) ?? SpokenTime.Read(said, part)) is { } heard)
        {
            time = heard.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            heardNote = " (the time read from the caller's words)";
        }
        var answer = await _scheduler.CheckAsync(day, time, part, ct);
        _answered = answer;
        _answeredSaid = said;
        if (answer.Ok)
            _offered = answer.Accepted ? [] : answer.Proposals;
        if (answer is { Ok: true, Accepted: true })
            _acceptedChoice = answer.Slot;

        if (!answer.Ok)
        {
            // the calendar cannot be asked: the caller's words are kept as the time only when they hold a definite time (the model gave an exact one with them): the team can only call at a time, so
            // "this evening" is not kept, the caller is asked for a definite one
            var definite = !string.IsNullOrWhiteSpace(said) && !string.IsNullOrWhiteSpace(time);
            if (!definite)
                _answeredSaid = null;
            return (Json(new { ok = false, unavailable = true, instruction = T(definite ? "slotUnavailableWords" : "slotUnavailable") }),
                $"lookup {plan.Source!.Name}: {answer.Error}{(definite ? "" : " (no definite time: the caller is asked for one)")}");
        }
        object Choice(SlotChoice c) => new { says = c.Says, day = c.Day, time = c.Time };
        if (answer.Accepted)
            return (Json(new { ok = true, accepted = true, slot = Choice(answer.Slot!), instruction = T("slotAccepted", ("says", _scheduler.Say(answer.Slot!.Start))) }),
                $"lookup {plan.Source!.Name}: that time is free and accepted{heardNote}");
        var why = T("slotWhy_" + answer.Reason);
        // "choose": the caller gave no exact time (a part of the day, "whenever"): nothing was refused, free times are to be offered
        var choose = answer.Reason == "choose";
        var instruction = T(answer.Proposals.Count == 0 ? "slotNoneFree" : choose ? "slotChoose" : "slotNotBookable", ("why", why));
        // the time that was refused is part of the answer: the model may say it back ("12:30 is taken"), and the number guard knows the application gave it
        var refused = choose ? null : new { day, time };
        return (Json(new { ok = true, accepted = false, reason = answer.Reason, why, asked = refused, proposals = answer.Proposals.Select(Choice).ToList(), count = answer.Proposals.Count, instruction }),
            choose ? $"lookup {plan.Source!.Name}: no exact time, {answer.Proposals.Count} free time(s) offered" : $"lookup {plan.Source!.Name}: not bookable ({answer.Reason}), {answer.Proposals.Count} nearer free time(s) offered{heardNote}");
    }

    // The checked time taken into the call (under the brain's lock): an accepted time is saved in the flow's time field and kept for the row; when the calendar could not be asked,
    // the caller's own words are what the field holds (the team will set the time). A later check that is refused changes nothing.
    private int? _freeToSayTurn;   // the caller's turn in which a time was accepted and the caller has not been told yet

    // "Good news, that time is free." before a read-back that follows the check in the same reply, once. The application says it because nothing the model says is spoken after a read-back
    // (seen on every demo call: the details were read out and the caller was never told the time was free). Empty at any other time.
    private string TakeSlotFreeLine()
    {
        if (_freeToSayTurn != _memory.Turn)
            return "";
        _freeToSayTurn = null;
        return Policy.Policy.Current.Text("slotFreeLine");
    }

    public void ApplyLookupEffects()
    {
        var answer = _answered;
        _answered = null;
        if (answer is null || _flow.Fields.FirstOrDefault(f => f.Slot) is not { } field)
            return;
        if (answer is { Ok: true, Accepted: true, Slot: { } slot } && _scheduler is not null)
        {
            var says = _scheduler.Say(slot.Start);
            _slot = new SlotState(slot.Start, slot.End, says, _scheduler.TimeZoneId, string.IsNullOrWhiteSpace(_answeredSaid) ? says : _answeredSaid);
            _memory.Save(field.Name, says);
            _memory.ReadBackAgain();
            _freeToSayTurn = _memory.Turn;   // a read-back in this same reply says first that the time is free
        }
        else if (!answer.Ok && !string.IsNullOrWhiteSpace(_answeredSaid))
        {
            _slot = null;
            _memory.Save(field.Name, _answeredSaid);
        }
    }

    public bool IsSlotField(string field) => _memory.Field(field) is { Slot: true };

    // The date of the first of the coming days that is that day of the week, from the scheduler's list of days (the one the model is given)
    private string? DateOf(DayOfWeek weekday) =>
        _scheduler?.Days().Split("; ").Select(d => d.Split(" = ")).FirstOrDefault(p => p.Length == 2 && p[0].StartsWith(weekday.ToString(), StringComparison.Ordinal)) is { } hit
            ? hit[1]
            : null;

    // The line for the prompt: what day it is, and that the time of a meeting is the application's to accept (only when there is a calendar to ask)
    public string? TodayLine =>
        _scheduler is { Available: true } && _flow.Fields.Any(f => f.Slot) ? T("promptToday", ("today", _scheduler.Today()), ("zone", _scheduler.TimeZoneId), ("days", _scheduler.Days())) : null;

    // A time the application accepted is on the request: the row is written, the calendar is asked now and the caller is told only if it said yes
    public bool HasSlot => _slot is not null;

    // A time is set but the caller's words name another clear one ("change the time to twelve thirty"), before the request is saved: that day (the day they name, else the
    // set one) and time, for the system to check. Null when the words name no time, or the same one. Seen in the scripted calls: the model said "let me check that time",
    // checked nothing, and the next "yes" saved the old time
    public (string Day, string Time)? ChangedTime(string? words)
    {
        if (_slot is null || _memory.RequestSubmitted || _acceptedChoice is not { } set || SpokenTime.Read(words, null) is not { } time)
            return null;
        var day = SpokenTime.Weekday(words) is { } named ? DateOf(named) ?? set.Day : set.Day;
        var clock = time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return day == set.Day && clock == set.Time ? null : (day, clock);
    }

    public async Task<bool> BookSavedAsync(CancellationToken ct)
    {
        if (_slot is null || _scheduler is null || _pendingSave is null || _memory.RequestId is not { Length: > 0 } meetingRef)
            return false;
        var saved = await _pendingSave;
        return saved.Ok && await _scheduler.BookAsync(meetingRef, ct);
    }

    // What the caller hears once the meeting is on the calendar: the flow's own words ({when}: the time as the calendar says it). Empty when the flow has none.
    public string ScheduledSpeech() =>
        string.IsNullOrWhiteSpace(_flow.Completion.ClosingScheduled) ? "" : FlowText.Fill(_flow.Completion.ClosingScheduled, _memory.Known);
}
