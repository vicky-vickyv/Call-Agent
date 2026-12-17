using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVRAgent.Api.Controllers;

// Serves the dev-phone Razor view (token/options APIs stay on PhoneController).
[AllowAnonymous] // auth gate is the middleware in Program.cs
public sealed class PhonePageController : Controller
{
    [HttpGet("/phone")]
    public IActionResult Index() => View("~/Views/Phone/Index.cshtml");
}
