using IVRAgent.Application.Auth;

namespace IVRAgent.Application.Services;

public interface IAuthService
{
    Task<AppUserInfo?> ValidateAsync(string login, string password, CancellationToken ct);
    Task TouchLastLoginAsync(int userId, CancellationToken ct);
}

public sealed class AuthService : IAuthService
{
    private readonly IAppUserStore _users;

    public AuthService(IAppUserStore users) => _users = users;

    public Task<AppUserInfo?> ValidateAsync(string login, string password, CancellationToken ct) =>
        _users.FindVerifiedAsync(login, password, ct);

    public Task TouchLastLoginAsync(int userId, CancellationToken ct) =>
        _users.TouchLastLoginAsync(userId, ct);
}
