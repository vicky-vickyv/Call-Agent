namespace IVRAgent.Application.Auth;

// Permission keys stored in dbo.AppPermission and copied onto the sign-in cookie.
// Code checks these keys. It does not check role names, so a future role is a database row.
public static class Permissions
{
    public const string ClaimType = "permission";
    public const string PolicyPrefix = "perm:";

    public const string PageOverview = "page.overview";
    public const string PageCalls = "page.calls";
    public const string PageWebPhone = "page.webphone";
    public const string PageAppointments = "page.appointments";
    public const string PageLeads = "page.leads";
    public const string PageAnalytics = "page.analytics";
    public const string PageInsights = "page.insights";
    public const string PagePerformance = "page.performance";
    public const string PageJobs = "page.jobs";
    public const string PageKnowledge = "page.knowledge";
    public const string PageAdmin = "page.admin";
    public const string SetupManage = "setup.manage";

    public static readonly string[] All =
    [
        PageOverview, PageCalls, PageWebPhone, PageAppointments, PageLeads,
        PageAnalytics, PageInsights, PagePerformance, PageJobs, PageKnowledge, PageAdmin,
        SetupManage,
    ];

    // Pages inside /dashboard. The web phone is a separate URL.
    public static readonly string[] DashboardPages =
    [
        PageOverview, PageCalls, PageAppointments, PageLeads,
        PageAnalytics, PageInsights, PagePerformance, PageJobs, PageKnowledge, PageAdmin,
    ];

    // Review rows shown on Overview, Call history, and Leads, and on the intelligence pages.
    public static readonly string[] CallReviewPages =
    [
        PageOverview, PageCalls, PageLeads, PageAnalytics, PageInsights, PagePerformance,
    ];

    // Opening one call from Overview or Call history.
    public static readonly string[] CallDetailPages = [PageOverview, PageCalls];
}
