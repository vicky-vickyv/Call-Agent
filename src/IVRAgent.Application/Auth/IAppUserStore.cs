namespace IVRAgent.Application.Auth;

public sealed record AppUserInfo(
    int UserId,
    string UserName,
    string Email,
    string? DisplayName,
    string? RoleName,
    IReadOnlyList<string> Permissions);

// An operator row for the dashboard Users page: never salt or password hash.
public sealed record AppOperatorInfo(int UserId, string UserName, string? Email, string? DisplayName, bool Active, DateTime? LastLoginUtc);

public interface IAppUserStore
{
    Task<AppUserInfo?> FindVerifiedAsync(string login, string password, CancellationToken ct);
    Task TouchLastLoginAsync(int userId, CancellationToken ct);
    // Every operator for the dashboard; null when the table cannot be read.
    Task<IReadOnlyList<AppOperatorInfo>?> ListAsync(CancellationToken ct);
}
