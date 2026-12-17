using System.Globalization;
using System.Security.Claims;
using IVRAgent.Application.Auth;
using IVRAgent.Application.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVRAgent.Api.Controllers;

public sealed record LoginRequest(string? Login, string? Password, bool RememberMe);

// Browser sign-in for the operations dashboard. Twilio webhooks and the voice pipeline do not use this.
[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly ILogger<AuthController> _logger;
    private readonly IWebHostEnvironment _environment;

    public AuthController(IAuthService auth, ILogger<AuthController> logger, IWebHostEnvironment environment)
    {
        _auth = auth;
        _logger = logger;
        _environment = environment;
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest? request, CancellationToken ct)
    {
        var login = request?.Login?.Trim() ?? "";
        var password = request?.Password ?? "";
        if (login.Length is 0 or > 200 || password.Length is 0 or > 200)
            return BadRequest(new { error = "Enter your email or username and password." });

        AppUserInfo? user;
        try
        {
            user = await _auth.ValidateAsync(login, password, ct);
        }
        catch (InvalidOperationException ex)
        {
            var message = _environment.IsProduction() ? "Sign-in is unavailable because the database is not ready." : ex.Message;
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = message });
        }

        if (user is null)
        {
            _logger.LogInformation("AUTH sign-in failed");
            return Unauthorized(new { error = "Invalid email/username or password." });
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.UserId.ToString(CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.UserName),
            new(ClaimTypes.Email, user.Email),
            new("display_name", user.DisplayName ?? user.UserName),
        };
        if (!string.IsNullOrEmpty(user.RoleName))
            claims.Add(new Claim(ClaimTypes.Role, user.RoleName));
        foreach (var permission in user.Permissions.Distinct(StringComparer.Ordinal))
            claims.Add(new Claim(Permissions.ClaimType, permission));

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

        var properties = new AuthenticationProperties
        {
            IsPersistent = request!.RememberMe,
            AllowRefresh = true,
            ExpiresUtc = request.RememberMe ? DateTimeOffset.UtcNow.AddDays(14) : DateTimeOffset.UtcNow.AddHours(8),
        };
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), properties);
        await _auth.TouchLastLoginAsync(user.UserId, ct);
        _logger.LogInformation("AUTH operator signed in");
        return Ok(new { ok = true, displayName = user.DisplayName ?? user.UserName, redirect = HomeFor(user.Permissions) });
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        Response.Cookies.Delete("IVRCall.Auth", new CookieOptions
        {
            Path = "/",
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
        });
        return Ok(new { ok = true });
    }

    [HttpGet("session")]
    [AllowAnonymous]
    public IActionResult Session()
    {
        var signedIn = User.Identity?.IsAuthenticated == true;
        var permissions = signedIn
            ? User.FindAll(Permissions.ClaimType).Select(c => c.Value).Distinct(StringComparer.Ordinal).ToArray()
            : [];
        return Ok(new
        {
            authenticated = signedIn,
            displayName = signedIn ? User.FindFirst("display_name")?.Value ?? User.Identity?.Name : null,
            role = signedIn ? User.FindFirst(ClaimTypes.Role)?.Value : null,
            permissions,
            home = signedIn ? HomeFor(permissions) : null,
        });
    }

    // Dashboard when the account has any console page. Web phone only when that is the sole page.
    // An account with no permissions still returns /dashboard; that page answers 403.
    private static string HomeFor(IEnumerable<string> permissions)
    {
        var held = permissions as IReadOnlySet<string> ?? permissions.ToHashSet(StringComparer.Ordinal);
        if (Permissions.DashboardPages.Any(held.Contains))
            return "/dashboard";
        if (held.Contains(Permissions.PageWebPhone))
            return "/phone";
        return "/dashboard";
    }
}
