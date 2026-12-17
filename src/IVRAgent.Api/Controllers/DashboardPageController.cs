using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVRAgent.Api.Controllers;

// Serves the operator dashboard Razor view (JSON APIs stay on Features/Dashboard).
[AllowAnonymous] // auth gate is the middleware in Program.cs (same as old static pages)
public sealed class DashboardPageController : Controller
{
    [HttpGet("/dashboard")]
    public IActionResult Index() => View("~/Views/Dashboard/Index.cshtml");
}
