namespace IVRAgent.Domain.Entities.IvrAgent;

public class AppPermission
{
    public int PermissionId { get; set; }

    public string Key { get; set; } = null!;

    public string? Description { get; set; }

    public ICollection<AppRolePermission> RolePermissions { get; set; } = new List<AppRolePermission>();
}
