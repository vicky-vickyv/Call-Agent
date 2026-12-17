namespace IVRAgent.Domain.Entities.IvrAgent;

public sealed class Meeting
{
    public int MeetingId { get; set; }
    public string MeetingRef { get; set; } = "";
    public string CallSid { get; set; } = "";
    public int? CallHistoryId { get; set; }
    public string Kind { get; set; } = "";
    public string Source { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Topic { get; set; }
    public string Channel { get; set; } = "video";
    public string CustomerName { get; set; } = "";
    public string? CompanyName { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public Guid? ProjectsUserId { get; set; }
    public int? ProjectsProjectId { get; set; }
    public string? PreferredText { get; set; }
    public DateTime? StartsAtUtc { get; set; }
    public DateTime? EndsAtUtc { get; set; }
    public int DurationMinutes { get; set; } = 30;
    public string? TimeZone { get; set; }
    public string Status { get; set; } = "requested";
    public string? CalendarId { get; set; }
    public string? CalendarEventId { get; set; }
    public string? CalendarEventUrl { get; set; }
    public string SyncStatus { get; set; } = "none";
    public int SyncAttempts { get; set; }
    public string? SyncError { get; set; }
    public DateTime? SyncedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
