namespace IVRAgent.Application.Options;

// Mail the agent sends (appsettings "Mail"). Reports go to a verified caller's address ON FILE, never to one spoken on a call.
// Nothing is sent, and no report is offered, until the realm's account is filled in AND either RedirectAllTo or SendToCallers is set.
public sealed class MailOptions
{
    public const string Section = "Mail";

    public string Connection { get; set; } = "Data";       // the agent's own database
    public string Table { get; set; } = "";                // the outbox there (Sql/21-mail-outbox.sql)
    public string RedirectAllTo { get; set; } = "";        // test machines: EVERY mail goes here instead of to the caller
    public bool SendToCallers { get; set; }                // real use: mail goes to the caller's own address on file
    public int DailyLimit { get; set; } = 5;               // reports, and separately reported issues, for one caller in 24 hours
    public string IssueTable { get; set; } = "";           // issues reported on calls, in the agent's database (Sql/22-issue-report.sql)
    public List<string> SupportTo { get; set; } = [];      // who is mailed a problem with an app (RedirectAllTo still wins)
    public List<string> AlertTo { get; set; } = [];        // who is told that a problem could not be mailed to support; empty: SupportTo (RedirectAllTo still wins)
    public Dictionary<string, MailAccount> Accounts { get; set; } = new(StringComparer.OrdinalIgnoreCase); // by realm: "Projects", "Sales"

    public MailAccount? AccountFor(string realm) =>
        Accounts.GetValueOrDefault(realm) is { Host.Length: > 0, From.Length: > 0, Password.Length: > 0 } account
        && (RedirectAllTo.Length > 0 || SendToCallers) ? account : null;

    // the realm's account for a mail to the support team: callers are not involved, so it needs only someone to send to
    public MailAccount? SupportAccountFor(string realm) =>
        Accounts.GetValueOrDefault(realm) is { Host.Length: > 0, From.Length: > 0, Password.Length: > 0 } account
        && (RedirectAllTo.Length > 0 || SupportTo.Count > 0) ? account : null;
}

public sealed class MailAccount
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public string FromName { get; set; } = "";
}
