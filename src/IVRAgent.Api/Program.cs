using System.Net;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using IVRAgent.Api.Auth;
using IVRAgent.Api.Infrastructure;
using IVRAgent.Application.Auth;
using IVRAgent.Api.Phone;
using IVRAgent.Application.Calendar;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Options;
using IVRAgent.Infrastructure;
using IVRAgent.Infrastructure.Calendar;
using IVRAgent.Infrastructure.Diagnostics;
using IVRAgent.Infrastructure.External.Twilio;
using IVRAgent.Voice;
using IVRAgent.Voice.Calls;
using IVRAgent.Voice.Flows;
using IVRAgent.Voice.Knowledge;
using IVRAgent.Voice.Llm;
using IVRAgent.Voice.Policy;
using IVRAgent.Voice.Speak;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettings(builder.Environment.EnvironmentName, builder.Environment.ContentRootPath);

{
    var configured = builder.Configuration["Agent:PolicyFile"];
    var file = string.IsNullOrWhiteSpace(configured) ? "Data/policy.json" : configured;
    Policy.Current = Policy.Load(Path.IsPathRooted(file) ? file : Path.Combine(builder.Environment.ContentRootPath, file));
}

builder.Logging.AddFile(o =>
{
    var root = builder.Configuration["Logging:File:RootPath"];
    o.RootPath = string.IsNullOrWhiteSpace(root) ? builder.Environment.ContentRootPath : root;
    o.TextBuilder = OneLineLogTextBuilder.Instance;
});

builder.Services.Configure<DeepgramOptions>(builder.Configuration.GetSection(DeepgramOptions.Section));
builder.Services.Configure<OpenAiOptions>(builder.Configuration.GetSection(OpenAiOptions.Section));
builder.Services.Configure<TwilioOptions>(builder.Configuration.GetSection(TwilioOptions.Section));
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.Section));
builder.Services.Configure<MailOptions>(builder.Configuration.GetSection(MailOptions.Section));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var timeouts = builder.Configuration.GetSection("Agent:Timeouts").Get<TimeoutsOptions>() ?? new TimeoutsOptions();

builder.Services.AddHttpClient<AuraTts>(c =>
{
    c.BaseAddress = AuraTts.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(timeouts.SpeechSeconds);
});
builder.Services.AddHttpClient<OpenAiChat>(c =>
{
    c.BaseAddress = OpenAiChat.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(timeouts.ChatSeconds);
    c.DefaultRequestVersion = HttpVersion.Version20;
    c.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
})
.SetHandlerLifetime(Timeout.InfiniteTimeSpan)
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(20),
    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
    KeepAlivePingDelay = TimeSpan.FromSeconds(30),
    KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
    KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
    EnableMultipleHttp2Connections = true,
});
builder.Services.AddHttpClient<TwilioPing>(c =>
{
    c.BaseAddress = TwilioPing.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(timeouts.TwilioCheckSeconds);
});
builder.Services.AddHttpClient<ICalendar, GoogleCalendar>(c =>
{
    c.BaseAddress = GoogleCalendar.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(timeouts.CalendarSeconds);
});
builder.Services.AddHttpClient("DashboardOpenAI", c =>
{
    c.BaseAddress = OpenAiChat.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(timeouts.DashboardChatSeconds);
});
builder.Services.AddHttpClient<IVRAgent.Voice.Calls.OpenAiReviewModel>(c =>
{
    c.BaseAddress = OpenAiChat.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(Math.Max(10, builder.Configuration.GetValue("Agent:PostCall:Analysis:TimeoutSeconds", 120)));
});
builder.Services.AddTransient<IVRAgent.Voice.Calls.IReviewModel>(sp => sp.GetRequiredService<IVRAgent.Voice.Calls.OpenAiReviewModel>());
builder.Services.AddHttpClient<IVRAgent.Voice.Calls.DeepgramSecondTranscriber>(c =>
{
    c.BaseAddress = IVRAgent.Voice.Calls.DeepgramSecondTranscriber.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(Math.Max(10, builder.Configuration.GetValue("Agent:PostCall:SecondTranscript:TimeoutSeconds", 120)));
});
builder.Services.AddTransient<IVRAgent.Voice.Calls.ISecondTranscriber>(sp => sp.GetRequiredService<IVRAgent.Voice.Calls.DeepgramSecondTranscriber>());
builder.Services.AddHttpClient<IVRAgent.Infrastructure.External.Twilio.TwilioRecordings>(c =>
{
    c.BaseAddress = IVRAgent.Infrastructure.External.Twilio.TwilioRecordings.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(120);   // an hour's recording is about 115 MB on two channels
});
builder.Services.AddTransient<IVRAgent.Application.Abstractions.ITwilioRecordings>(sp => sp.GetRequiredService<IVRAgent.Infrastructure.External.Twilio.TwilioRecordings>());
builder.Services.AddHttpClient<IVRAgent.Application.Abstractions.ITwilioCalls, IVRAgent.Infrastructure.External.Twilio.TwilioCalls>(c =>
{
    c.BaseAddress = IVRAgent.Infrastructure.External.Twilio.TwilioRecordings.BaseAddress;
    c.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddVoiceRuntime();
builder.Services.AddSingleton<IVRAgent.Infrastructure.Analysis.AnalysisReader>();
builder.Services.AddSingleton<IHostEnvironmentInfo, HostEnvironmentInfo>();

builder.Services.AddControllersWithViews();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "IVRCall.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.LoginPath = "/login";
    options.AccessDeniedPath = "/login";
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        context.Response.Redirect("/login");
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        context.Response.Redirect("/login");
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
builder.Services.AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

app.Logger.LogInformation("STARTUP environment={Environment} contentRoot={ContentRoot}",
    app.Environment.EnvironmentName, app.Environment.ContentRootPath);

app.Services.GetRequiredService<ConfigCheck>().LogReport();
_ = Task.Run(() => app.Services.GetRequiredService<ConnectionProbe>().RunAsync(app.Lifetime.ApplicationStopping));

var twilioLinks = TwilioLinks.From(app.Configuration["PublicUrl"]);
if (twilioLinks.Ok)
    app.Logger.LogInformation("TWILIO webhooks: voice={Voice} status={Status} (set both in the Twilio console, HTTP POST)",
        twilioLinks.VoiceUrl, twilioLinks.StatusUrl);
else
    app.Logger.LogWarning("TWILIO not linked: {Problem}", twilioLinks.Problem);
if (!app.Services.GetRequiredService<IOptions<TwilioOptions>>().Value.ValidateSignature)
    app.Logger.LogWarning("TWILIO signature check is OFF (Twilio:ValidateSignature=false): anyone can call the webhooks");

_ = app.Services.GetRequiredService<FlowStore>();
_ = app.Services.GetRequiredService<RecordingStore>();
_ = app.Services.GetRequiredService<CallStore>();
_ = app.Services.GetRequiredService<CallHistoryWriter>();

app.UseForwardedHeaders();
// Skip HTTPS redirect in Development so IIS Express HTTP (and local http profile) can show /login without a cert.
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();

app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var signedIn = context.User.Identity?.IsAuthenticated == true;
    if (path.Equals("/", StringComparison.Ordinal))
    {
        if (!signedIn)
            context.Response.Redirect("/login");
        else if (PermissionChecks.HasAny(context.User, Permissions.DashboardPages))
            context.Response.Redirect("/dashboard");
        else if (PermissionChecks.Has(context.User, Permissions.PageWebPhone))
            context.Response.Redirect("/phone");
        else
            await WriteDeniedPage(context);
        return;
    }

    var dashboardPage = path.Equals("/dashboard", StringComparison.OrdinalIgnoreCase)
                     || path.Equals("/dashboard.html", StringComparison.OrdinalIgnoreCase);
    var phonePage = path.Equals("/phone", StringComparison.OrdinalIgnoreCase)
                 || path.Equals("/phone.html", StringComparison.OrdinalIgnoreCase);
    var swagger = path.StartsWithSegments("/swagger", StringComparison.OrdinalIgnoreCase);
    if ((dashboardPage || phonePage || swagger) && !signedIn)
    {
        context.Response.Redirect("/login");
        return;
    }

    if (dashboardPage && !PermissionChecks.HasAny(context.User, Permissions.DashboardPages))
    {
        await WriteDeniedPage(context);
        return;
    }
    if (phonePage && !PermissionChecks.Has(context.User, Permissions.PageWebPhone))
    {
        await WriteDeniedPage(context);
        return;
    }
    if (swagger && !PermissionChecks.Has(context.User, Permissions.SetupManage))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await next();
});

app.UseSwagger();
app.UseSwaggerUI();
app.UseStaticFiles();

app.MapGet("/login.html", () => Results.Redirect("/login"));
app.MapGet("/dashboard.html", () => Results.Redirect("/dashboard"));
app.MapGet("/phone.html", () => Results.Redirect("/phone"));

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapControllers();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Account}/{action=Login}/{id?}");
app.MapTwilioStream();

app.Run();

static async Task WriteDeniedPage(HttpContext context)
{
    context.Response.StatusCode = StatusCodes.Status403Forbidden;
    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.WriteAsync("""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><title>Access denied</title></head>
        <body style="font-family:sans-serif;padding:2rem">
        <p>Your account does not have access to this page.</p>
        <button type="button" onclick="fetch('/api/auth/logout',{method:'POST',credentials:'same-origin'}).then(()=>location.replace('/login'))">Sign out</button>
        </body></html>
        """);
}

// The web host as a type the tests can start (WebApplicationFactory<Program>)
public partial class Program { }
