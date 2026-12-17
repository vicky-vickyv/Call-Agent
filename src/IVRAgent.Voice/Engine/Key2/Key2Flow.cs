using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Calendar;
using IVRAgent.Voice.Brain;
using IVRAgent.Voice.Llm;

namespace IVRAgent.Voice.Engine.Key2;

// What the call already knows about the caller. Name and phone are not asked for again; they are read back before anything is saved.
public sealed record DemoCaller(string CallSid, string? Name = null, string? Phone = null, string? UserId = null, string? Company = null);

// Key 2, booking a demo, in one place: name, company, callback number and time, read back, saved on a clear yes.
// The model says what the caller said (Key2Understanding). The code asks the questions, has the calendar check the time, and books.
// Key 3, when nobody on the team can be reached, takes the same details for a call back (CallBack): the time is then only what the caller
// would like, so no calendar is asked and no time is promised.
public sealed class Key2Flow(IChatStreamer model, IMeetingScheduler? calendar, ISubmissionStore store, IDataAccess? data, DemoCaller caller, string tag) : ICallFlow
{
    private const string AskName = "Could I start with your full name please?";
    private const string AskCompany = "And what company are you calling from?";
    private const string AskPhone = "Please type the best phone number to reach you on, on your keypad, then press the pound key.";
    private const string AskWhen = "Which day, and what time suits you?";
    private const string AskCallTime = "When would be a good time for the team to call you back?";
    private const string AnythingElse = "Is there anything else I can help you with?";

    private string? _name = Clean(caller.Name);
    private string? _company = Clean(caller.Company);
    private string? _phone = Digits(caller.Phone) is { Length: >= 7 and <= 15 } number ? number : null;
    private SlotChoice? _slot;                             // a time the calendar accepted
    private string? _when;                                 // that time as it is said, or the caller's words when the calendar cannot be asked
    private string? _whenWords;                            // the caller's own words for it
    private IReadOnlyList<SlotChoice> _offered = [];       // free times just offered
    private string? _day, _time;                           // half of a time, waiting for the other half
    private (string Day, TimeOnly Time)? _night;           // "eleven PM": morning or night?
    private bool _readBack;                                // the details were just read out: a yes books
    private bool _cutOff;                                  // the caller spoke over them, so they were not all heard
    private bool _takingMessage;
    private int _failures;                                 // turns running in which the model failed
    private bool _offeredAfterFailing;
    private bool _cancelled;                               // they no longer want the demo, but are still on the line
    private bool _arriving;                                // the next words are the ones that asked for the demo
    private string _last = "";

    public bool Ended { get; private set; }
    public int Saved { get; private set; }
    public bool Booked { get; private set; }
    public Func<string, Task>? SayNow { get; set; }
    public Func<string, Task>? SayPart { get; set; }
    public Action<string>? Trail { get; set; }
    // where a request is also written as a row: the database and table the demo flow file names
    public (string Connection, string Table)? SaveTo { get; init; }
    public bool CallBack { get; init; }
    private string Flow => CallBack ? "callback_request" : "demo_request";

    // The caller asked for the demo in their own words and the next thing handled is those words: a name or a time in them is taken, and
    // when there is none, only the next question is asked.
    public void Arriving() => _arriving = true;

    // a yes said over the read-back books nothing: the details are read again first
    public void CutOff(string? heard = null) => _cutOff |= _readBack;

    public EngineRequest? Preview(string words) =>
        Ended || _takingMessage || words.Length == 0 || IsKeys(words) ? null : Key2Understanding.Request(Context(), _last, words, CallBack);

    // what the call says when key 2 is pressed
    public string Start() => _last = $"{(CallBack ? Policy.Policy.Current.Text("transferNobody") : "Sure, let's set up a demo request.")} {Next()}";

    public async Task<string> HandleAsync(string words, CancellationToken ct = default)
    {
        words = words.Trim();
        Said? understood = null;
        var said = await Reply(words, s => understood = s, ct);
        Trail?.Invoke(JsonSerializer.Serialize(new
        {
            at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), call = tag, desk = CallBack ? "callback" : "demo", heard = IsKeys(words) ? "[keypad]" : words, understood, said,
        }));
        _last = said;
        _arriving = false;
        if (SayPart is not null)
            await SayPart(said);
        return said;
    }

    private static bool IsKeys(string words) => words.TrimEnd('#') is { Length: > 0 } keys && keys.All(char.IsAsciiDigit);

    private async Task<string> Reply(string words, Action<Said> note, CancellationToken ct)
    {
        if (Ended)
            return "Goodbye.";
        // keys: the callback number
        if (IsKeys(words))
        {
            var keys = words.TrimEnd('#');
            if (keys.Length is < 7 or > 15)
                return "That doesn't look like a whole phone number. " + AskPhone;
            _phone = keys;
            return Then("Got it.");
        }
        if (_takingMessage)
        {
            _takingMessage = false;
            return PassOn(words);
        }
        if (_cancelled && Regex.IsMatch(words, @"^(no|nope|no thanks|no thank you|that's all|that is all|nothing( else)?)( thanks| thank you)?\W*$", RegexOptions.IgnoreCase))
            return Goodbye("No problem.");
        if (_offeredAfterFailing)
        {
            _offeredAfterFailing = false;
            if (Regex.IsMatch(words, KeepsFailing.Yes, RegexOptions.IgnoreCase))
            {
                _takingMessage = true;
                return "Sure, go ahead with your message.";
            }
            if (Regex.IsMatch(words, KeepsFailing.No, RegexOptions.IgnoreCase))
                return "No problem. Could you say that again?";
        }
        // "use a different number": the new one is typed
        if (_phone is not null && !_cancelled && WantsAnotherNumber(words))
        {
            _phone = null;
            _readBack = false;
            return $"Sure. {AskPhone}";
        }
        // a plain yes to the read-back needs no model
        if (_readBack && Regex.IsMatch(words, @"^(yes|yeah|yep|sure|correct|that's right|go ahead|book it|please do|sounds good|perfect)([ ,]+(please|book it|go ahead|that's right|do it))?\W*$", RegexOptions.IgnoreCase))
            return await Book(ct);
        if (Regex.IsMatch(words, @"\b(repeat|say that again|come again|pardon)\b", RegexOptions.IgnoreCase) && _last.Length > 0)
            return _last;
        if (CallBack && Regex.IsMatch(words, @"\b(transfer|connect) me\b|\b(speak|talk) (to|with) (a |an |some)(one|body|person|human|agent)\b", RegexOptions.IgnoreCase))
            return $"Nobody is free right now, but they'll call you back. {Next()}";
        if (_night is { } late && Regex.Match(words, @"\b(morning|night|evening|a\.?m|p\.?m)\b", RegexOptions.IgnoreCase) is { Success: true } which)
        {
            _night = null;
            var morning = which.Value.StartsWith("m", StringComparison.OrdinalIgnoreCase) || which.Value.StartsWith("a", StringComparison.OrdinalIgnoreCase);
            var isMorning = late.Time.Hour < 12;
            return await Check(late.Day, morning == isMorning ? late.Time : late.Time.AddHours(12), null, words, ct);
        }

        Said s;
        try
        {
            s = await Key2Understanding.ReadAsync(model, Context(), _last, words, tag, ct, CallBack);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (++_failures < 2)
                return "Sorry, I didn't catch that. Could you say it again?";
            _offeredAfterFailing = true;
            return KeepsFailing.Offer;
        }
        _failures = 0;
        note(s);

        switch (s.Kind)
        {
            case "cancel" when !_cancelled:
                return Cancel();
            // done, but the details were read out and nothing said no to them: they are not thrown away without asking
            case "bye" when _readBack && !_cancelled && !_last.EndsWith(BeforeYouGo, StringComparison.Ordinal)
                    && !Regex.IsMatch(words, @"\b(no|not|don't|cancel|never ?mind)\b", RegexOptions.IgnoreCase):
                return BeforeYouGo;
            case "no" when _last.EndsWith(BeforeYouGo, StringComparison.Ordinal):
            case "bye":
                return Goodbye(_cancelled ? "No problem." : $"No problem, {Nothing}.");
            case "message":
                if (s.Message.Length > 0)
                    return PassOn(s.Message);
                _takingMessage = true;
                return "Sure, go ahead with your message.";
        }
        if (_cancelled)
        {
            // they want it after all, or they are done, or they are told what can still be done
            var again = s.Kind == "detail"
                || Regex.IsMatch(words, CallBack ? @"\bcall( me)?( back)?\b" : @"\bdemo\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(words, @"\b(no|not|don't|cancel)\b", RegexOptions.IgnoreCase);
            if (!again)
                return s.Kind is "no" or "cancel" ? Goodbye("No problem.")
                    : $"I can take a message for the team, or {(CallBack ? "arrange the call back" : "set up the demo")} after all. Which would you like?";
            _cancelled = false;
            if (s is { Name: "", Company: "", Day: "", Time: "", Part: "", Pick: 0, When: "" })
                return Then("Sure.");
        }

        // "change the company name to this company": no name was given
        if (Regex.IsMatch(s.Company, NotAName, RegexOptions.IgnoreCase))
            s = s with { Company = "" };
        if (AskedToChange(s, words) is { } asked)
            return asked;

        // details: only what the caller's own words hold is taken
        var changed = false;
        if (s.Name.Length > 0 && Heard(s.Name, words) && AsSpelled(s.Name, words) is var name && name != _name)
            (_name, changed) = (name, true);
        if (s.Company.Length > 0 && Heard(s.Company, words) && AsSpelled(s.Company, words) is var company && company != _company)
            (_company, changed) = (company, true);

        // a call back: when to ring is kept in the caller's own words
        if (CallBack)
        {
            var when = s.When.Length > 0 && Heard(s.When, words) ? s.When
                // the model sometimes files "tomorrow morning" as a day and a part of it and leaves the words out
                : s is { Day: "", Time: "", Part: "" } ? "" : WhenSaid(words);
            if (when.Length > 0)
                (_when, _whenWords, changed) = (when.TrimEnd('.', '?', '!'), when, true);
            if (changed)
                return Then("Thanks.");
            return Otherwise(s, words) ?? await Book(ct);
        }

        // a time: one of those offered, or a day and an hour
        var chosen = s.Pick >= 1 && s.Pick <= _offered.Count ? _offered[s.Pick - 1]
            : s.Kind == "yes" && _offered.Count == 1 ? _offered[0] : null;
        if (chosen is not null)
            return await Check(chosen.Day, TimeOnly.Parse(chosen.Time, CultureInfo.InvariantCulture), null, words, ct);

        var asking = _when is null && _name is not null && _company is not null && _phone is not null;
        var day = Day(s.Day, words);
        // "around two or three": which one is theirs to say
        if (s.Pick == 0 && Regex.Match(words, $@"(?<!\bthe )\b(?<a>{Hour})( ?[ap]\.?m\.?)? or (?<b>{Hour})\b", RegexOptions.IgnoreCase) is { Success: true } either)
        {
            (_day, _slot, _when, _readBack) = (day ?? _day ?? _slot?.Day, null, null, false);
            return $"Would you like {either.Groups["a"].Value.ToLowerInvariant()} or {either.Groups["b"].Value.ToLowerInvariant()}?";
        }
        TimeOnly? time = TimeOnly.TryParse(s.Time, CultureInfo.InvariantCulture, out var told) ? told
            : day is not null || asking || _day is not null ? SpokenTime.Read(words, s.Part.Length > 0 ? s.Part : null) : null;
        if (day is not null || time is not null || s.Part.Length > 0)
        {
            day ??= _day ?? _slot?.Day ?? (_offered.Count > 0 ? _offered[0].Day : null);
            time ??= _time is null ? null : TimeOnly.Parse(_time, CultureInfo.InvariantCulture);
            if (day is null && time is { } lone)
            {
                _time = lone.ToString("HH:mm", CultureInfo.InvariantCulture);
                return "Which day would you like that?";
            }
            // speech recognition often hears AM as PM: a time in the night is asked about before it is checked
            if (time is { Hour: >= 21 or < 5 } night && !Regex.IsMatch(words, @"\b(morning|night|evening|midnight)\b", RegexOptions.IgnoreCase))
            {
                _night = (day!, night);
                return $"Do you mean {night.ToString("h:mm", CultureInfo.InvariantCulture)} in the morning, or at night?";
            }
            return await Check(day, time, s.Part, words, ct);
        }

        if (changed)
            return Then("Thanks.");
        return Otherwise(s, words) ?? await Book(ct);
    }

    private const string BeforeYouGo = "Before you go, shall I send that request?";
    private const string Hour = "1[0-2]|[1-9]|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve";
    // words that stand for a company without naming it
    private const string NotAName = @"^((this|that|the|my|our|a|an|another|different|new|same|other)( |$))+(company|business|one|name)?$|^(company|business|name)$";

    // "let's change the time" with no new one: ask for it. Until it is given, a yes books nothing.
    private string? AskedToChange(Said s, string words)
    {
        var what = Regex.Match(words, @"\b(change|different|another|wrong|update|correct)\b[^.?!]{0,25}?\b(?<what>time|timing|day|date|company|name)\b", RegexOptions.IgnoreCase)
            .Groups["what"].Value.ToLowerInvariant();
        if (what == "company" && s.Company.Length == 0)
        {
            _readBack = false;
            return "Sure. What's the company's name?";
        }
        if (what == "name" && s.Name.Length == 0 && s.Company.Length == 0)
        {
            _readBack = false;
            return words.Contains("company", StringComparison.OrdinalIgnoreCase) ? "Sure. What's the company's name?" : "Sure. What name should I put down?";
        }
        if (what is not ("time" or "timing" or "day" or "date") || s is not { Day: "", Time: "", Part: "", Pick: 0, When: "" })
            return null;
        // a new time on the same day needs only the hour
        (_day, _slot, _when, _whenWords, _offered, _readBack) = (what is "time" or "timing" ? _slot?.Day : null, null, null, null, [], false);
        return CallBack ? $"Sure. {AskCallTime}" : _day is null ? "Sure. Which day, and what time would you like instead?" : "Sure. What time would you like instead?";
    }

    // nothing new was given: what to say. Null: it was a yes to the read-back, so it is saved
    private string? Otherwise(Said s, string words)
    {
        if (_readBack)
        {
            if (s.Kind == "yes" && CallerYes.Of(words) == CallerYes.Answer.Yes)
                return null;
            if (s.Kind == "no")
            {
                _readBack = false;
                return "No problem. What should I change?";
            }
        }
        if (_arriving)
            return Next();
        return s.Kind == "question"
            ? $"I can't answer that, but the team can {(CallBack ? "when they call" : "at the demo")}. {Next()}"
            : $"Sorry, I didn't catch that. {Next()}";
    }

    private string Nothing => CallBack ? "I won't ask for a call back" : "I haven't booked anything";

    // from the first word about time to the end: "actually make it tomorrow morning please" is "tomorrow morning"
    private static string WhenSaid(string words)
    {
        const string hour = @"(\d|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|noon|lunch)";
        var from = Regex.Match(words,
            $@"\b(any ?time|today|tonight|tomorrow|(next|this) \w+|(on )?(mon|tues|wednes|thurs|fri|satur|sun)day|(after|before|around|by|at) {hour}|in the (morning|afternoon|evening)|morning|afternoon|evening|noon|\d).*",
            RegexOptions.IgnoreCase);
        return Regex.Replace(from.Success ? from.Value : words, @"[\s,]*(please|instead|thanks|thank you)?\W*$", "", RegexOptions.IgnoreCase);
    }

    private bool WantsAnotherNumber(string words) =>
        !words.Contains("company", StringComparison.OrdinalIgnoreCase)
        && (Regex.IsMatch(words, @"\b(another|different|new|other|change|wrong)\b[^.?!]{0,25}\b(number|phone)\b|\b(number|phone)( number)? (is |was )?(wrong|not right|incorrect)\b", RegexOptions.IgnoreCase)
            || _last.EndsWith("What should I change?", StringComparison.Ordinal) && Regex.IsMatch(words, @"\b(number|phone)\b", RegexOptions.IgnoreCase));

    // nothing is booked, and the call stays open
    private string Cancel()
    {
        _cancelled = true;
        (_slot, _when, _whenWords, _offered, _night, _day, _time, _readBack) = (null, null, null, [], null, null, null, false);
        return $"No problem, {Nothing}. {AnythingElse}";
    }

    private string Goodbye(string first)
    {
        Ended = true;
        return $"{first} Thanks for calling. Goodbye.";
    }

    // the next thing to say after something was taken
    private string Then(string first) => $"{first} {Next()}";

    private string Next()
    {
        _readBack = false;
        _cutOff = false;
        if (_cancelled) return AnythingElse;
        if (_name is null) return AskName;
        if (_company is null) return AskCompany;
        if (_phone is null) return AskPhone;
        if (_when is null)
            return CallBack ? AskCallTime : _offered.Count > 0 ? $"I have {Choices(_offered)}. Which suits you?" : AskWhen;
        _readBack = true;
        if (CallBack)
            return $"So that's {_name} from {_company}, and we'll call you back on {Spoken(_phone)}; the best time for you is {_when}. Is that right?";
        return $"So that's {_name} from {_company}, for {_when}, and we'll call you on {Spoken(_phone)}, unless you'd like another number. Shall I book it?";
    }

    // free times as they are said: times on the same day name the day once, "4 pm, 4:30 pm or 5 pm on Friday the 11th"
    private static string Choices(IReadOnlyList<SlotChoice> free)
    {
        var says = free.Take(3).Select(f => f.Says).ToList();
        static string Or(List<string> items) => items.Count == 1 ? items[0] : $"{string.Join(", ", items[..^1])} or {items[^1]}";
        var parts = says.Select(s => s.Split(" at ", 2)).ToList();
        return says.Count > 1 && parts.All(p => p.Length == 2 && p[0] == parts[0][0])
            ? $"{Or(parts.Select(p => p[1]).ToList())} on {parts[0][0]}"
            : Or(says);
    }

    // a North American number is said without its leading 1, so it falls into its usual groups
    private static string Spoken(string phone) => SpokenNumbers.Speakable(phone.Length == 11 && phone[0] == '1' ? phone[1..] : phone);

    // the calendar decides about a time: free, or why not and what is free nearby
    private async Task<string> Check(string? day, TimeOnly? time, string? part, string words, CancellationToken ct)
    {
        var clock = time?.ToString("HH:mm", CultureInfo.InvariantCulture);
        (_day, _time) = (null, null);
        if (calendar is not { Available: true })
            return NoCalendar(day, clock, words);
        if (SayNow is not null)
            await SayNow("Let me check that for you.");
        var answer = await calendar.CheckAsync(day, clock, string.IsNullOrEmpty(part) ? null : part, ct);
        if (!answer.Ok)
            return NoCalendar(day, clock, words);

        if (answer is { Accepted: true, Slot: { } slot })
        {
            (_slot, _when, _whenWords, _offered) = (slot, calendar.Say(slot.Start), words, []);
            return Then("Good news, that time is free.");
        }
        // a time that is refused leaves one already accepted as it was, but it must be agreed again
        _readBack = false;
        _offered = answer.Proposals.Take(3).ToList();
        var why = answer.Reason == "choose" ? "" : $"Sorry, {Policy.Policy.Current.Text("slotWhy_" + answer.Reason)}. ";
        if (_offered.Count == 0)
            return $"{why}I couldn't find a free time then. Which other day would suit you?";
        // the caller is changing the time: the old one no longer stands
        (_slot, _when) = (null, null);
        _day = day;
        return $"{why}I have {Choices(_offered)}. Which suits you?";
    }

    // without the calendar the caller's own words are kept as the time, if they name a definite one; the team confirms it
    private string NoCalendar(string? day, string? clock, string words)
    {
        if (day is null && clock is null || clock is null)
            return "I can't check times at the moment. Which day, and what exact time would you like?";
        (_slot, _when, _whenWords) = (null, words.TrimEnd('.', '?', '!'), words);
        return Then("I can't check the calendar right now, so the team will confirm that time.");
    }

    private async Task<string> Book(CancellationToken ct)
    {
        if (_cutOff)
            return $"Let me read that again, so you hear all of it. {Next()}";
        _readBack = false;
        if (Booked)
            return "That request is already in.";
        var fields = new Dictionary<string, string> { ["name"] = _name!, ["company"] = _company!, ["phone"] = _phone!, [CallBack ? "preferred_time" : "when"] = _when! };
        string id;
        try
        {
            id = store.Save(Flow, Flow, caller.CallSid, fields, null);
        }
        catch (Exception)
        {
            return "Sorry, I couldn't save that just now. Shall I try again?";
        }
        Booked = true;
        Saved++;
        Ended = true;

        var written = data is not null && SaveTo is { } to && (await data.InsertAsync(to.Connection, to.Table, Row(id), tag, CancellationToken.None)).Ok;
        // "scheduled" is said only when the calendar itself says yes
        var scheduled = written && _slot is not null && calendar is not null && await calendar.BookAsync(id, ct);
        var first = _name!.Split(' ')[0];
        if (CallBack)
            return $"Thanks, {first}. Your request is in, and someone from the team will call you back as soon as they can. Goodbye.";
        return scheduled
            ? $"Thanks, {first}. Your demo is scheduled for {_when}. Goodbye."
            : $"Thanks, {first}. Your demo request is in, and someone from the team will confirm the time with you very soon. Goodbye.";
    }

    // the request as one row of the meetings table (the same columns the demo flow file writes)
    private Dictionary<string, object?> Row(string id) => CallBack ? new()
    {
        ["MeetingRef"] = id,
        ["CallSid"] = caller.CallSid,
        ["Kind"] = "bd_callback",
        ["Source"] = "transfer_unanswered",
        ["Title"] = $"Call back: {_name}, {_company}",
        ["Channel"] = "phone",
        ["DurationMinutes"] = "15",
        ["CustomerName"] = _name,
        ["CompanyName"] = _company,
        ["Phone"] = _phone,
        ["ProjectsUserId"] = caller.UserId,
        ["PreferredText"] = _whenWords,
    } : new()
    {
        ["MeetingRef"] = id,
        ["CallSid"] = caller.CallSid,
        ["Kind"] = "demo",
        ["Source"] = "caller_asked",
        ["Title"] = $"Demo: {_name}, {_company}",
        ["Channel"] = "video",
        ["CustomerName"] = _name,
        ["CompanyName"] = _company,
        ["Phone"] = _phone,
        ["ProjectsUserId"] = caller.UserId,
        ["PreferredText"] = _whenWords,
        ["StartsAtUtc"] = _slot?.Start.UtcDateTime,
        ["EndsAtUtc"] = _slot?.End.UtcDateTime,
        ["TimeZone"] = _slot is null ? null : calendar?.TimeZoneId,
        ["SyncStatus"] = _slot is null ? "none" : "pending",
    };

    private string PassOn(string message)
    {
        try
        {
            store.Save("message", Flow, caller.CallSid, new Dictionary<string, string>(), message);
        }
        catch (Exception)
        {
            return $"Sorry, I couldn't save your message. {Next()}";
        }
        Saved++;
        return Then("Thanks, I've passed your message to the team.");
    }

    private string Context()
    {
        var offered = _offered.Count == 0 ? "" : "\nOffered times: " + string.Join("; ", _offered.Select((o, i) => $"{i + 1} = {o.Says}"));
        return calendar is { Available: true } ? $"Today is {calendar.Today()}. The coming days: {calendar.Days()}.{offered}" : $"Today is {DateTime.Today:dddd yyyy-MM-dd}.{offered}";
    }

    // the day the model worked out, put right when the caller named another day of the week
    private string? Day(string day, string words)
    {
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return null;
        if (SpokenTime.Weekday(words) is not { } named || date.DayOfWeek == named)
            return day;
        return calendar?.Days().Split("; ").Select(d => d.Split(" = ")).FirstOrDefault(p => p.Length == 2 && p[0].StartsWith(named.ToString(), StringComparison.Ordinal))?[1] ?? day;
    }

    // every word of the value is a word the caller said: a name or company the model made up is not taken
    private static bool Heard(string value, string words)
    {
        var said = Words(words).ToHashSet();
        var wanted = Words(value).ToList();
        return wanted.Count > 0 && wanted.All(said.Contains);
    }

    private const string Letters = @"\b[A-Za-z]\b(?:[ .\-]+[A-Za-z]\b){2,}\.?";

    // a name spelled out is the word it spells: "t a c m e" is "Tacme", "I B M" is "IBM"
    private static string Spelled(string value) => Regex.Replace(value, Letters, m => Joined(m.Value));

    private static string Joined(string spelled)
    {
        var letters = new string(spelled.Where(char.IsLetter).ToArray()).ToUpperInvariant();
        return letters.Length <= 4 ? letters : letters[0] + letters[1..].ToLowerInvariant();
    }

    // "Elroy, e l r o i": the spelling wins over how the word was heard
    private static string AsSpelled(string value, string words)
    {
        value = Spelled(value);
        foreach (Match run in Regex.Matches(words, Letters))
        {
            var word = Joined(run.Value);
            value = Regex.Replace(value, @"[A-Za-z]{3,}", m =>
                Math.Abs(m.Length - word.Length) <= 1 && m.Value.Zip(word).TakeWhile(p => char.ToLowerInvariant(p.First) == char.ToLowerInvariant(p.Second)).Count() >= Math.Max(2, word.Length - 2)
                    ? word : m.Value);
        }
        return value;
    }

    private static IEnumerable<string> Words(string text) => Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value);
    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    private static string Digits(string? text) => new((text ?? "").Where(char.IsAsciiDigit).ToArray());
}
