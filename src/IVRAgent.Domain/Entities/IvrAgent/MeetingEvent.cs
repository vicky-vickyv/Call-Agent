namespace IVRAgent.Domain.Entities.IvrAgent;

public sealed class MeetingEvent
{
    public int MeetingEventId { get; set; }
    public int MeetingId { get; set; }
    public DateTime At { get; set; }
    public string Event { get; set; } = "";
    public string? Detail { get; set; }
}
