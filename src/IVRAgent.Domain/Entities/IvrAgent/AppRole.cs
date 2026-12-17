namespace IVRAgent.Domain.Entities.IvrAgent;

public class AppRole
{
    public int RoleId { get; set; }

    public string Name { get; set; } = null!;

    public string? Description { get; set; }

    public ICollection<AppUser> Users { get; set; } = new List<AppUser>();

    public ICollection<AppRolePermission> RolePermissions { get; set; } = new List<AppRolePermission>();
}
