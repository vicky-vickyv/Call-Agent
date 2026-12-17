using System.Security.Claims;
using IVRAgent.Application.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace IVRAgent.Api.Auth;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
public sealed class RequiresPermissionAttribute : AuthorizeAttribute
{
    public RequiresPermissionAttribute(string permission)
        : base(Permissions.PolicyPrefix + permission)
    {
    }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
public sealed class RequiresAnyPermissionAttribute : AuthorizeAttribute
{
    public RequiresAnyPermissionAttribute(params string[] permissions)
        : base(Permissions.PolicyPrefix + string.Join('|', permissions))
    {
    }
}

public sealed class PermissionRequirement : IAuthorizationRequirement
{
    public PermissionRequirement(IReadOnlyList<string> anyOf) => AnyOf = anyOf;

    public IReadOnlyList<string> AnyOf { get; }
}

public sealed class PermissionAuthorizationHandler : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (requirement.AnyOf.Any(permission => context.User.HasClaim(Permissions.ClaimType, permission)))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

// Turns perm:page.jobs and perm:page.overview|page.calls into a permission requirement.
// Any other policy name is left to the normal ASP.NET provider.
public sealed class PermissionPolicyProvider : IAuthorizationPolicyProvider
{
    private readonly DefaultAuthorizationPolicyProvider _fallback;

    public PermissionPolicyProvider(IOptions<AuthorizationOptions> options) =>
        _fallback = new DefaultAuthorizationPolicyProvider(options);

    public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => _fallback.GetDefaultPolicyAsync();

    public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => _fallback.GetFallbackPolicyAsync();

    public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (!policyName.StartsWith(Permissions.PolicyPrefix, StringComparison.Ordinal))
            return _fallback.GetPolicyAsync(policyName);

        var keys = policyName[Permissions.PolicyPrefix.Length..]
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var policy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .AddRequirements(new PermissionRequirement(keys))
            .Build();
        return Task.FromResult<AuthorizationPolicy?>(policy);
    }
}

public static class PermissionChecks
{
    public static bool Has(ClaimsPrincipal user, string permission) =>
        user.Identity?.IsAuthenticated == true && user.HasClaim(Permissions.ClaimType, permission);

    public static bool HasAny(ClaimsPrincipal user, IEnumerable<string> permissions) =>
        user.Identity?.IsAuthenticated == true && permissions.Any(permission => user.HasClaim(Permissions.ClaimType, permission));
}
