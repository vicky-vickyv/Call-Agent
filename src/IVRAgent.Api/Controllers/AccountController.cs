using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVRAgent.Api.Controllers;

[AllowAnonymous]
public sealed class AccountController : Controller
{
    [HttpGet("/login")]
    public IActionResult Login() => View();
}
