namespace IVRAgent.Application.Calendar;

// The calendar the agent books into, as an interface so tests run offline with a fake. Times are absolute (UTC offsets); the time zone is only what the event shows.
// A result never throws for a calendar problem: it says what went wrong and whether trying again later can help (Retry: a busy service, a lost connection;
// not a refused key or a bad request).
public interface ICalendar
{
    // False when the calendar is switched off or not set up (Agent:Calendar): nothing is asked of it
    bool Ready { get; }

    // The busy stretches of the calendar between two moments
    Task<FreeBusyResult> FreeBusyAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    // Creates the event under the id the request names: asked again with the same id (a retry after a lost answer) it is the same event, never a second one
    Task<CalendarEventResult> CreateEventAsync(CalendarEventRequest request, CancellationToken ct);

    // Removes an event; one that is already gone counts as removed
    Task<CalendarResult> DeleteEventAsync(string eventId, CancellationToken ct);
}

public sealed record BusyInterval(DateTimeOffset Start, DateTimeOffset End);

// EventId: made from the meeting's own reference (GoogleCalendar.EventIdFor), so the same meeting is always the same event
public sealed record CalendarEventRequest(string EventId, string Title, string? Description, DateTimeOffset Start, DateTimeOffset End, string TimeZone, string MeetingRef);

public sealed record CalendarResult(bool Ok, string? Error = null, bool Retry = false);

public sealed record CalendarEventResult(bool Ok, string? EventId, string? Url, string? Error, bool Retry);

public sealed record FreeBusyResult(bool Ok, IReadOnlyList<BusyInterval> Busy, string? Error, bool Retry)
{
    public static FreeBusyResult Failed(string error, bool retry) => new(false, [], error, retry);
}
