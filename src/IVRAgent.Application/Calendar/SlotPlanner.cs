using System.Globalization;
using IVRAgent.Application.Options;

namespace IVRAgent.Application.Calendar;

// The rules for a meeting's time, decided by the application and never by the model. There are only two checks: the time is not in the past, and it does not overlap a meeting that is
// already on the calendar (no two meetings at the same time). Any day and any hour is accepted. When a time is refused, or the caller gave no exact time, the nearest free times are
// offered, on the grid of the meeting length and inside the hours free times are OFFERED in (Agent:Calendar: OfferFrom, OfferTo; weekends included): a caller who names a time outside
// them is still taken at their word. Pure: the busy stretches and "now" are given, so it runs without a calendar.
public sealed class SlotPlanner
{
    public const int MostProposals = 3;

    private readonly CalendarOptions _options;
    private readonly TimeZoneInfo _zone;
    private readonly TimeSpan _from;
    private readonly TimeSpan _to;

    public SlotPlanner(CalendarOptions options)
    {
        _options = options;
        _zone = Zone(options.TimeZone);
        _from = TimeSpan.TryParse(options.OfferFrom, CultureInfo.InvariantCulture, out var from) ? from : TimeSpan.FromHours(9);
        _to = TimeSpan.TryParse(options.OfferTo, CultureInfo.InvariantCulture, out var to) && to > _from ? to : TimeSpan.FromHours(18);
    }

    public TimeSpan Length => TimeSpan.FromMinutes(Math.Max(5, _options.SlotMinutes));

    // How far ahead free times are looked for when they are offered
    public int OfferDays => Math.Max(1, _options.OfferDaysAhead);

    private static TimeZoneInfo Zone(string? name)
    {
        try
        {
            return string.IsNullOrWhiteSpace(name) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(name.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;   // an unknown zone is read as UTC (the config check shows the name)
        }
    }

    // The moment a day and a clock time in the calendar's zone are
    public DateTimeOffset At(DateOnly day, TimeOnly time)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, _zone.GetUtcOffset(local));
    }

    public DateTimeOffset InZone(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, _zone);

    // Whether this day and time is a booking that may be made: ahead of now, and free
    public SlotCheck Evaluate(DateOnly day, TimeOnly time, DateTimeOffset now, IReadOnlyList<BusyInterval> busy)
    {
        var start = At(day, time);
        var end = start + Length;
        if (start >= now && !OnTheGrid(start))
            return new SlotCheck(false, "off_grid", start, end, Neighbours(start, now, busy));   // 9:15 is no slot: the slots around it are offered
        var reason = Reason(start, end, now, busy);
        return reason is null
            ? new SlotCheck(true, "ok", start, end, [])
            : new SlotCheck(false, reason, start, end, Proposals(start, now, busy, TimeSpan.Zero, _to));
    }

    // past | taken (it overlaps a meeting already on the calendar); null: it may be booked
    private static string? Reason(DateTimeOffset start, DateTimeOffset end, DateTimeOffset now, IReadOnlyList<BusyInterval> busy)
    {
        if (start < now)
            return "past";
        return busy.Any(b => b.Start < end && b.End > start) ? "taken" : null;
    }

    // Meetings are fixed slots of the meeting length that start on its boundaries counted from midnight (with 30 minutes: 9:00 to 9:30, 9:30 to 10:00 ...): a meeting never starts at 9:15,
    // so one booking cannot take half of two slots
    private bool OnTheGrid(DateTimeOffset start) => InZone(start).TimeOfDay.TotalMinutes % Length.TotalMinutes == 0;

    // A time that is no slot: the slots just before and just after it, then the ones after, that are free and not past, the nearest three, in time order
    private List<DateTimeOffset> Neighbours(DateTimeOffset asked, DateTimeOffset now, IReadOnlyList<BusyInterval> busy)
    {
        var local = InZone(asked);
        var floor = asked - TimeSpan.FromMinutes(local.TimeOfDay.TotalMinutes % Length.TotalMinutes);
        var candidates = new List<DateTimeOffset> { floor };
        for (var i = 1; i <= 8; i++)
            candidates.Add(floor + i * Length);
        return candidates.Where(c => Reason(c, c + Length, now, busy) is null).Take(MostProposals).OrderBy(c => c).ToList();
    }

    // The nearest free times from the asked one (or from now, when that is later), inside the offer hours and the part of the day [partFrom, partTo), on the grid of the meeting length
    private List<DateTimeOffset> Proposals(DateTimeOffset asked, DateTimeOffset now, IReadOnlyList<BusyInterval> busy, TimeSpan partFrom, TimeSpan partTo)
    {
        var last = now.AddDays(OfferDays);
        var from = InZone(asked > now ? asked : now);
        var found = new List<DateTimeOffset>();
        for (var day = DateOnly.FromDateTime(from.Date); found.Count < MostProposals && At(day, TimeOnly.MinValue) <= last; day = day.AddDays(1))
        {
            for (var t = _from; t + Length <= _to && found.Count < MostProposals; t += Length)
            {
                if (t < partFrom || t >= partTo)
                    continue;
                var start = At(day, TimeOnly.FromTimeSpan(t));
                if (start < from || start > last)
                    continue;
                if (Reason(start, start + Length, now, busy) is null)
                    found.Add(start);
            }
        }
        return found;
    }

    // The caller gave no exact time: only a part of the day ("evening"), or nothing ("whenever", "as soon as possible"), and maybe a day. Nothing is accepted and nothing is guessed:
    // the nearest free times inside that part are offered (from that day when there is room, else from the next). part: morning | afternoon | evening | anything else
    public SlotCheck Suggest(DateOnly? day, string? part, DateTimeOffset now, IReadOnlyList<BusyInterval> busy)
    {
        var (partFrom, partTo) = Part(part);
        var asked = day is { } d ? At(d, TimeOnly.MinValue) : now;
        var proposals = Proposals(asked, now, busy, partFrom, partTo);
        return new SlotCheck(false, day is { } named ? ReasonForDay(named, now, proposals) : "choose", null, null, proposals);
    }

    // Why the day the caller named has no exact time to give: it is already past, or nothing is free on it in that part of the day (the model says so and offers the nearest
    // times), or it is open and the caller has to choose
    private string ReasonForDay(DateOnly day, DateTimeOffset now, List<DateTimeOffset> proposals)
    {
        if (day < DateOnly.FromDateTime(InZone(now).Date))
            return "past";
        return proposals.Any(p => DateOnly.FromDateTime(InZone(p).Date) == day) ? "choose" : "none_that_day";
    }

    private (TimeSpan From, TimeSpan To) Part(string? part)
    {
        var noon = TimeSpan.TryParse(_options.MorningEnds, CultureInfo.InvariantCulture, out var morning) && morning > _from && morning < _to ? morning : TimeSpan.FromHours(12);
        var afternoon = TimeSpan.TryParse(_options.AfternoonEnds, CultureInfo.InvariantCulture, out var after) && after > noon && after < _to ? after : TimeSpan.FromHours(16);
        return (part ?? "").Trim().ToLowerInvariant() switch
        {
            "morning" => (_from, noon),
            "afternoon" => (noon, afternoon),
            "evening" => (afternoon, _to),
            _ => (_from, _to),
        };
    }

    // "Friday the 6th of November at 3 pm" / "at 3:30 pm" / "at 12 noon", in the calendar's zone; with the zone's spoken name when the settings give one ("India time").
    // The day as an ordinal: the voice read "Monday 30 November" as "Monday thirty November".
    public string Say(DateTimeOffset moment, bool withZone = false)
    {
        var local = InZone(moment);
        var clock = local is { Hour: 12, Minute: 0 } ? "12 noon"
            : local.Minute == 0 ? local.ToString("h tt", CultureInfo.InvariantCulture) : local.ToString("h:mm tt", CultureInfo.InvariantCulture);
        var text = $"{SayDay(local.DateTime)} at {clock.ToLowerInvariant()}";
        return withZone && !string.IsNullOrWhiteSpace(_options.TimeZoneName) ? $"{text} {_options.TimeZoneName.Trim()}" : text;
    }

    // What day and time it is now, for the model to resolve "tomorrow" and "Thursday" against
    public string Today(DateTimeOffset now)
    {
        var local = InZone(now);
        return $"{SayDay(local.DateTime)} {local.Year}, {local.ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant()}";
    }

    // "Monday the 30th of November": how a day is said (the model copies it from the lists it is given)
    public static string SayDay(DateTime day) => $"{day.ToString("dddd", CultureInfo.InvariantCulture)} the {Ordinal(day.Day)} of {day.ToString("MMMM", CultureInfo.InvariantCulture)}";

    private static string Ordinal(int n) => n + (n % 100 is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });

    // The coming days with their dates ("Wednesday 4 November = 2026-11-04; ..."), from today: the model takes a day's date from this list instead of working it out
    // (seen live: "coming Wednesday" on Tuesday 3 November was asked for as Monday 9 November)
    public string Days(DateTimeOffset now, int count = 14)
    {
        var today = InZone(now).Date;
        return string.Join("; ", Enumerable.Range(0, count).Select(i => today.AddDays(i)).Select(d =>
            $"{SayDay(d)} = {d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"));
    }
}

// Reason: ok | past | taken (and, with no exact time: choose | none_that_day | past). Alternatives: the nearest free times (empty when it is accepted).
public sealed record SlotCheck(bool Accepted, string Reason, DateTimeOffset? Start, DateTimeOffset? End, IReadOnlyList<DateTimeOffset> Alternatives);
