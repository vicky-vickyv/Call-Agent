using System;
using System.Collections.Generic;

namespace IVRAgent.Domain.Entities.IvrAgent;

public partial class AppUser
{
    public int UserId { get; set; }

    public string UserName { get; set; } = null!;

    public string Email { get; set; } = null!;

    public string? DisplayName { get; set; }

    public Guid Salt { get; set; }

    public byte[] PassHash { get; set; } = null!;

    public bool IsActive { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? LastLoginAt { get; set; }

    public int? RoleId { get; set; }

    public AppRole? Role { get; set; }
}
