using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Auth;
using IVRAgent.Application.Calendar;
using IVRAgent.Application.Dashboard;
using IVRAgent.Application.Services;
using IVRAgent.Infrastructure.Auth;
using IVRAgent.Infrastructure.Calendar;
using IVRAgent.Infrastructure.Dashboard;
using IVRAgent.Infrastructure.Diagnostics;
using IVRAgent.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace IVRAgent.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var dataCs = config.GetConnectionString("Data");
        // Factory only — do not also AddDbContext (EF Core 9 registers scoped options that break
        // singleton factory resolution from the root provider).
        // Used by AppUserStore / DashboardHistoryReader / MeetingCalendarSync.
        // Without ConnectionStrings:Data the app still starts (ConfigCheck names it missing at start-up); only what reads that database fails, when it is used.
        services.AddDbContextFactory<IvrAgentDbContext>(o =>
        {
            if (!string.IsNullOrWhiteSpace(dataCs))
                o.UseSqlServer(dataCs);
        });

        // A client's database is never mapped in C#: the flows read it through SqlDataAccess, by the connection name they give (ConnectionStrings:<name>).

        services.AddSingleton<IDataAccess, SqlDataAccess>();
        services.AddSingleton<IMailSender, External.Mail.SmtpMailSender>();
        services.AddSingleton<IAppUserStore, AppUserStore>();
        services.AddSingleton<IDashboardHistoryReader, DashboardHistoryReader>();
        services.AddSingleton<IDashboardMeetingsReader, DashboardMeetingsReader>();
        services.AddSingleton<IDashboardJobsReader, DashboardJobsReader>();
        services.AddSingleton<IDashboardLeadsStore, DashboardLeadsStore>();
        services.AddSingleton<ILeadCapture, LeadCapture>();
        services.AddSingleton<IDashboardHealthMonitor, DashboardHealthMonitor>();
        services.AddSingleton<IAuthService, AuthService>();
        services.AddSingleton<IDashboardService, DashboardService>();
        services.AddSingleton<SecretsCheck>();
        services.AddSingleton<ConfigCheck>();
        services.AddSingleton<ConnectionProbe>();
        services.AddSingleton<MeetingCalendarSync>();
        services.AddHostedService(sp => sp.GetRequiredService<MeetingCalendarSync>());
        services.AddSingleton<IMeetingScheduler, Calendar.MeetingScheduler>();
        return services;
    }
}
