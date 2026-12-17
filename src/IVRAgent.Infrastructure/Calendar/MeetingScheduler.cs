using System.Globalization;
using IVRAgent.Application.Calendar;
using IVRAgent.Application.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Calendar;
public sealed class MeetingScheduler : IMeetingScheduler
{
    private readonly ICalendar _calendar;
    private readonly MeetingCalendarSync _sync;
    private readonly CalendarOptions _options;
    private readonly SlotPlanner _planner;
    private readonly TimeProvider _clock;
    private readonly ILogger<MeetingScheduler> _logger;

    public MeetingScheduler(ICalendar calendar, MeetingCalendarSync sync, IOptions<AgentOptions> options, ILogger<MeetingScheduler> logger, TimeProvider? clock = null)
    {
        _calendar = calendar;
        _sync = sync;
        _options = options.Value.Calendar;
        _planner = new SlotPlanner(_options);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private TimeSpan BookWithin => TimeSpan.FromSeconds(Math.Max(1, _options.BookWithinSeconds));

    public bool Available => _options.Enabled && _calendar.Ready && _sync.Active;

    public string TimeZoneId => string.IsNullOrWhiteSpace(_options.TimeZone) ? "UTC" : _options.TimeZone.Trim();

    public string Today() => _planner.Today(_clock.GetUtcNow());

    public string Days() => _planner.Days(_clock.GetUtcNow());

    public string Say(DateTimeOffset moment) => _planner.Say(moment, withZone: true);

    public async Task<SlotAnswer> CheckAsync(string? day, string? time, string? part, CancellationToken ct)
    {
        DateOnly? date = null;
        TimeOnly? clock = null;
        if (!string.IsNullOrWhiteSpace(day))
        {
            if (!DateOnly.TryParseExact(day.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return SlotAnswer.Failed("the day must be like 2026-11-06");
            date = d;
        }
        if (!string.IsNullOrWhiteSpace(time))
        {
            if (!TimeOnly.TryParseExact(time.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var c))
                return SlotAnswer.Failed("the time must be like 15:00 (24 hours)");
            if (date is null)
                return SlotAnswer.Failed("a time needs its day");
            clock = c;
        }
        if (!Available)
            return SlotAnswer.Failed("the calendar is not available");

        var now = _clock.GetUtcNow();
        var until = now.AddDays(_planner.OfferDays + 2);
        if (clock is { } asked && date is { } on && _planner.At(on, asked).AddDays(1) is var afterAsked && afterAsked > until)
            until = afterAsked;                                                                   // a time further ahead than the offers reach is still checked against the calendar
        var busy = await _calendar.FreeBusyAsync(now, until, ct);
        if (!busy.Ok)
        {
            _logger.LogWarning("CALENDAR free/busy failed: {Error}", busy.Error);
            return SlotAnswer.Failed("the calendar could not be read");
        }

        var check = clock is { } at ? _planner.Evaluate(date!.Value, at, now, busy.Busy) : _planner.Suggest(date, part, now, busy.Busy);   // no exact time: free times to choose from, never a guess
        return new SlotAnswer(true, check.Accepted, check.Reason, check.Accepted ? Choice(check.Start!.Value, check.End!.Value) : null,
            check.Alternatives.Select(start => Choice(start, start + _planner.Length)).ToList());
    }

    private SlotChoice Choice(DateTimeOffset start, DateTimeOffset end)
    {
        var local = _planner.InZone(start);
        return new SlotChoice(start, end, _planner.Say(start, withZone: false), local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), local.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    public async Task<bool> BookAsync(string meetingRef, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(BookWithin);   // the caller waits for it: after this the row stays pending and the background sync goes on
        try
        {
            return await _sync.SyncByRefAsync(meetingRef, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("CALENDAR the meeting was not on the calendar within {Seconds} s: the caller is told it is a request, the sync goes on", BookWithin.TotalSeconds);
            return false;
        }
    }
}
