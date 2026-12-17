namespace IVRAgent.Domain.Entities.IvrAgent;

public sealed class CallerAccess
{
    public int CallerAccessId { get; set; }
    public Guid ProjectsUserId { get; set; }
    public string Last10 { get; set; } = "";
    public Guid Salt { get; set; }
    public byte[] PassHash { get; set; } = [];
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
}
