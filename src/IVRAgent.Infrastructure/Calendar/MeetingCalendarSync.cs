using System.Globalization;
using IVRAgent.Application.Calendar;
using IVRAgent.Application.Options;
using IVRAgent.Domain.Entities.IvrAgent;
using IVRAgent.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVRAgent.Infrastructure.Calendar;

// Puts agreed meeting times on the calendar via EF LINQ on dbo.Meeting / dbo.MeetingEvent.
public sealed class MeetingCalendarSync : BackgroundService
{
    private readonly ICalendar _calendar;
    private readonly IDbContextFactory<IvrAgentDbContext> _dbFactory;
    private readonly CalendarOptions _options;
    private readonly ILogger<MeetingCalendarSync> _logger;
    private readonly TimeProvider _clock;

    public MeetingCalendarSync(ICalendar calendar, IDbContextFactory<IvrAgentDbContext> dbFactory, IOptions<AgentOptions> options, ILogger<MeetingCalendarSync> logger, TimeProvider? clock = null)
    {
        _calendar = calendar;
        _dbFactory = dbFactory;
        _options = options.Value.Calendar;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public bool Active => _options.Enabled && _calendar.Ready;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("CALENDAR is off (Agent:Calendar:Enabled): meetings are not put on a calendar");
            return;
        }
        if (!Active)
        {
            _logger.LogWarning("CALENDAR is on but not ready: it needs Agent:Calendar CalendarId and KeyFile");
            return;
        }
        _logger.LogInformation("CALENDAR meetings with an agreed time are put on the calendar every {Seconds} s (up to {Max} attempts each)", _options.SyncEverySeconds, _options.MaxSyncAttempts);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _options.SyncEverySeconds)), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CALENDAR the sync stopped for one round: it tries again");
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.RetryAfterErrorSeconds)), CancellationToken.None);
            }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (!Active)
            return 0;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var max = _options.MaxSyncAttempts;
        var waiting = await db.Meetings
            .Where(m => (m.SyncStatus == "pending" || m.SyncStatus == "failed")
                        && m.SyncAttempts < max
                        && m.StartsAtUtc != null)
            .OrderBy(m => m.MeetingId)
            .Take(20)
            .ToListAsync(ct);

        var done = 0;
        foreach (var meeting in waiting)
            if (await SyncOneAsync(db, meeting, ct))
                done++;
        return done;
    }

    public async Task<bool> SyncByRefAsync(string meetingRef, CancellationToken ct)
    {
        if (!Active)
            return false;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var meeting = await db.Meetings
            .Where(m => m.MeetingRef == meetingRef
                        && (m.SyncStatus == "pending" || m.SyncStatus == "failed")
                        && m.StartsAtUtc != null)
            .FirstOrDefaultAsync(ct);
        if (meeting is null)
            return false;
        return await SyncOneAsync(db, meeting, ct);
    }

    private async Task<bool> SyncOneAsync(IvrAgentDbContext db, Meeting meeting, CancellationToken ct)
    {
        if (meeting.StartsAtUtc is null)
        {
            _logger.LogWarning("CALENDAR a waiting meeting has no usable start: left as it is");
            return false;
        }

        var start = new DateTimeOffset(DateTime.SpecifyKind(meeting.StartsAtUtc.Value, DateTimeKind.Utc));
        var end = meeting.EndsAtUtc is { } ends && ends > meeting.StartsAtUtc.Value
            ? new DateTimeOffset(DateTime.SpecifyKind(ends, DateTimeKind.Utc))
            : start.AddMinutes(meeting.DurationMinutes > 0 ? meeting.DurationMinutes : 30);
        var zone = !string.IsNullOrWhiteSpace(meeting.TimeZone) ? meeting.TimeZone!
            : string.IsNullOrWhiteSpace(_options.TimeZone) ? "UTC" : _options.TimeZone;
        var attempts = meeting.SyncAttempts;

        var request = new CalendarEventRequest(
            GoogleCalendar.EventIdFor(meeting.MeetingRef),
            meeting.Title,
            Description(meeting),
            start,
            end,
            zone,
            meeting.MeetingRef);
        var result = await _calendar.CreateEventAsync(request, ct);
        var now = _clock.GetUtcNow().UtcDateTime;

        if (result.Ok)
        {
            meeting.Status = "scheduled";
            meeting.SyncStatus = "synced";
            meeting.CalendarId = _options.CalendarId;
            meeting.CalendarEventId = result.EventId;
            meeting.CalendarEventUrl = result.Url;
            meeting.SyncAttempts = attempts + 1;
            meeting.SyncError = null;
            meeting.SyncedAt = now;
            meeting.UpdatedAt = now;
            db.MeetingEvents.Add(new MeetingEvent
            {
                MeetingId = meeting.MeetingId,
                At = now,
                Event = "synced",
                Detail = Clip(result.Url is null ? "on the calendar" : "on the calendar: " + result.Url, 300),
            });
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("CALENDAR meeting {Ref} is on the calendar (attempt {Attempt})", meeting.MeetingRef, attempts + 1);
            return true;
        }

        var spent = !result.Retry || attempts + 1 >= _options.MaxSyncAttempts;
        var error = Clip(result.Error ?? "unknown error", 300);
        meeting.Status = spent ? "calendar_failed" : "requested";
        meeting.SyncStatus = "failed";
        meeting.SyncAttempts = spent ? Math.Max(attempts + 1, _options.MaxSyncAttempts) : attempts + 1;
        meeting.SyncError = error;
        meeting.UpdatedAt = now;
        db.MeetingEvents.Add(new MeetingEvent
        {
            MeetingId = meeting.MeetingId,
            At = now,
            Event = "sync_failed",
            Detail = error,
        });
        await db.SaveChangesAsync(ct);
        _logger.LogWarning("CALENDAR meeting {Ref} is not on the calendar (attempt {Attempt}{Last}): {Error}", meeting.MeetingRef, attempts + 1, spent ? ", no more attempts" : "", error);
        return false;
    }

    private static string Description(Meeting meeting)
    {
        var lines = new List<string> { $"Caller: {meeting.CustomerName}" };
        if (!string.IsNullOrWhiteSpace(meeting.CompanyName)) lines.Add($"Organisation: {meeting.CompanyName}");
        if (!string.IsNullOrWhiteSpace(meeting.Phone)) lines.Add($"Phone: {meeting.Phone}");
        if (!string.IsNullOrWhiteSpace(meeting.PreferredText)) lines.Add($"They said: {meeting.PreferredText}");
        lines.Add($"Reference: {meeting.MeetingRef}");
        return string.Join("\n", lines);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}
