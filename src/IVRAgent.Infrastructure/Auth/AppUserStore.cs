using System.Security.Cryptography;
using System.Text;
using IVRAgent.Application.Auth;
using IVRAgent.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVRAgent.Infrastructure.Auth;

// Operators who open the dashboard. Password check matches Sql/09-app-users.sql:
// HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), Salt), N'password')) → SHA256(UTF-16LE of saltGuid + password).
public sealed class AppUserStore : IAppUserStore
{
    private readonly IDbContextFactory<IvrAgentDbContext> _dbFactory;
    private readonly ILogger<AppUserStore> _logger;

    public AppUserStore(IDbContextFactory<IvrAgentDbContext> dbFactory, ILogger<AppUserStore> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<AppUserInfo?> FindVerifiedAsync(string login, string password, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var user = await db.AppUsers.AsNoTracking()
                .Where(u => u.IsActive && (u.Email == login || u.UserName == login))
                .FirstOrDefaultAsync(ct);
            if (user is null)
                return null;

            var expected = HashPassword(user.Salt, password);
            if (!CryptographicOperations.FixedTimeEquals(expected, user.PassHash))
                return null;

            string? roleName = null;
            List<string> permissions = [];
            if (user.RoleId is int roleId)
            {
                roleName = await db.AppRoles.AsNoTracking()
                    .Where(r => r.RoleId == roleId)
                    .Select(r => r.Name)
                    .FirstOrDefaultAsync(ct);
                permissions = await db.AppRolePermissions.AsNoTracking()
                    .Where(x => x.RoleId == roleId)
                    .Join(db.AppPermissions.AsNoTracking(), x => x.PermissionId, p => p.PermissionId, (x, p) => p.Key)
                    .ToListAsync(ct);
            }

            return new AppUserInfo(user.UserId, user.UserName, user.Email, user.DisplayName, roleName, permissions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "AUTH sign-in query failed");
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    public async Task TouchLastLoginAsync(int userId, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var user = await db.AppUsers.FirstOrDefaultAsync(u => u.UserId == userId, ct);
            if (user is null)
                return;
            user.LastLoginAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "AUTH could not record LastLoginAt for UserId {UserId}", userId);
        }
    }

    // Every operator, for the dashboard's Users page: never the salt or the hash. Null when the table cannot be read.
    public async Task<IReadOnlyList<AppOperatorInfo>?> ListAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            return await db.AppUsers.AsNoTracking()
                .OrderByDescending(u => u.IsActive)
                .ThenBy(u => u.UserName)
                .Take(500)
                .Select(u => new AppOperatorInfo(
                    u.UserId,
                    u.UserName,
                    u.Email,
                    u.DisplayName,
                    u.IsActive,
                    u.LastLoginAt.HasValue ? DateTime.SpecifyKind(u.LastLoginAt.Value, DateTimeKind.Utc) : null))
                .ToListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "AUTH the operators could not be listed");
            return null;
        }
    }

    // Matches SQL: HASHBYTES('SHA2_256', CONCAT(CONVERT(varchar(36), Salt), N'password'))
    // SQL CONVERT(varchar(36), uniqueidentifier) emits UPPERCASE hex; Guid.ToString() is lowercase.
    internal static byte[] HashPassword(Guid salt, string password)
    {
        var text = salt.ToString("D").ToUpperInvariant() + password;
        return SHA256.HashData(Encoding.Unicode.GetBytes(text));
    }
}
