using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;
using IVRAgent.Voice.Engine.Key1;
using IVRAgent.Voice.Mail;
using Microsoft.Extensions.Options;

namespace IVRAgent.Voice.Reports;

using Row = IReadOnlyDictionary<string, string?>;

// Emailing a report: whose address it goes to, the daily limit, the queue (dbo.MailOutbox in the agent's database) and, for the background sender,
// building the report from the client's database and sending it. The client databases are only read.
public sealed class ReportMail(IDataAccess db, IMailSender sender, IOptionsMonitor<MailOptions> options, ReportCatalog catalog, ILogger<ReportMail> logger, MailLayout? layout = null)
{
    private const int MaxAttempts = 3;
    private const int MaxRows = 3000;
    private MailOptions Settings => options.CurrentValue;
    private string Table => SqlGuard.QuoteTable(Settings.Table);

    public ReportCatalog Catalog => catalog;
    public bool Ready(string realm) => SqlGuard.IsTableName(Settings.Table) && catalog.Realm(realm) is not null && Settings.AccountFor(realm) is not null;
    public bool AnyReady => catalog.Realms.Any(r => Ready(r.Name));

    // the caller's address on file, or null when there is none
    public async Task<string?> AddressAsync(string realm, string userId, string tag, CancellationToken ct)
    {
        if (catalog.Realm(realm) is not { } known)
            return null;
        var rows = await Read("report address", realm, known.Email, new() { ["id"] = userId }, tag, ct);
        var email = rows.Rows.FirstOrDefault()?.GetValueOrDefault("email")?.Trim();
        // exactly one plain address
        return email is { Length: > 3 } && email.IndexOf('@') > 0 && email.IndexOfAny([' ', ';', ',']) < 0 ? email : null;
    }

    public async Task<bool> OverLimitAsync(string userId, string tag, CancellationToken ct)
    {
        var rows = await Read("reports today", Settings.Connection,
            $"SELECT COUNT(*) AS n FROM {Table} WHERE UserId = @id AND Status <> 'failed' AND CreatedUtc > DATEADD(hour, -24, SYSUTCDATETIME())",
            new() { ["id"] = userId }, tag, ct);
        return int.TryParse(rows.Rows.FirstOrDefault()?.GetValueOrDefault("n"), out var n) && n >= Settings.DailyLimit;
    }

    public async Task<bool> QueueAsync(Report report, string userId, string callSid, string tag, CancellationToken ct)
    {
        var saved = await db.InsertAsync(Settings.Connection, Settings.Table, new Dictionary<string, object?>
        {
            ["MailId"] = Guid.NewGuid(), ["CallSid"] = callSid, ["Realm"] = report.Realm, ["UserId"] = userId, ["Report"] = report.Key,
        }, tag, ct);
        if (!saved.Ok)
            logger.LogError("MAIL [{Tag}] the report could not be queued: {Error}", tag, saved.Error);
        return saved.Ok;
    }

    // ---- the background sender ----

    // a mail that was being sent when the app stopped may or may not have gone: it is not sent twice
    public Task<UpdateResult> CloseInterruptedAsync(CancellationToken ct) =>
        db.UpdateWhereAsync(Settings.Connection, Settings.Table,
            new Dictionary<string, object?> { ["Status"] = "failed", ["Error"] = "the app stopped while sending" },
            new Dictionary<string, object?> { ["Status"] = "sending" }, "mail", ct);

    public async Task SendPendingAsync(CancellationToken ct)
    {
        var due = await Read("mail due", Settings.Connection,
            $"SELECT TOP (10) CONVERT(varchar(36), MailId) AS id, Realm AS realm, UserId AS user_id, Report AS report, Attempts AS attempts FROM {Table} " +
            "WHERE Status = 'queued' AND (NextTryUtc IS NULL OR NextTryUtc <= SYSUTCDATETIME()) ORDER BY CreatedUtc", [], "mail", ct);
        foreach (var row in due.Rows)
            await SendOneAsync(row, ct);
    }

    private async Task SendOneAsync(Row row, CancellationToken ct)
    {
        var id = Guid.Parse(row["id"]!);
        var claimed = await Change(id, "queued", new() { ["Status"] = "sending" }, ct);
        if (claimed.Rows == 0)
            return;
        var attempts = int.Parse(row["attempts"]!, CultureInfo.InvariantCulture) + 1;
        string? error, to = null;
        try
        {
            var report = catalog.All.First(r => r.Key == row["report"] && r.Realm == row["realm"]);
            var account = Settings.AccountFor(report.Realm) ?? throw new InvalidOperationException("mail is not set up for " + report.Realm);
            var userId = row["user_id"]!;
            var address = await AddressAsync(report.Realm, userId, "mail", ct) ?? throw new InvalidOperationException("there is no email address on file");
            to = Settings.RedirectAllTo.Length > 0 ? Settings.RedirectAllTo : address;
            var (name, tables) = await BuildAsync(report, userId, ct);
            var pdf = ReportPdf.Build(report.Title, name, DateTime.Now, tables);
            var mail = (layout ?? new MailLayout("", () => account.FromName)).Write(new Notice("Your report is attached", report.Title, "brand",
                [$"Hello {name},", $"Attached is the report you asked for on the phone: {report.Title}."], [], null,
                "If you did not ask for it, please tell your administrator.", "You received this because a report was asked for on a phone call."));
            error = await sender.SendAsync(account, new MailMessageToSend(to, $"{report.Title} - {DateTime.Now:MMMM d, yyyy}", mail.Text,
                $"{report.Title.Replace(' ', '-')}-{DateTime.Now:yyyy-MM-dd}.pdf", pdf, mail.Html, mail.Logo), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex.Message;
        }

        if (error is null)
        {
            logger.LogInformation("MAIL report {Report} sent", row["report"]);
            await Change(id, "sending", new() { ["Status"] = "sent", ["SentUtc"] = DateTime.UtcNow, ["Attempts"] = attempts, ["ToEmail"] = to, ["Error"] = null }, ct);
            return;
        }
        logger.LogWarning("MAIL report {Report} was not sent (attempt {Attempt}): {Error}", row["report"], attempts, error);
        await Change(id, "sending", new()
        {
            ["Status"] = attempts >= MaxAttempts ? "failed" : "queued", ["Attempts"] = attempts, ["NextTryUtc"] = DateTime.UtcNow.AddMinutes(attempts * 2),
            ["Error"] = error.Length > 500 ? error[..500] : error,
        }, ct);
    }

    private Task<UpdateResult> Change(Guid id, string from, Dictionary<string, object?> set, CancellationToken ct) =>
        db.UpdateWhereAsync(Settings.Connection, Settings.Table, set, new Dictionary<string, object?> { ["MailId"] = id, ["Status"] = from }, "mail", ct);

    // the report's tables, read with the caller's own rights as they are now
    public async Task<(string Name, IReadOnlyList<ReportTable> Tables)> BuildAsync(Report report, string userId, CancellationToken ct)
    {
        var values = new Dictionary<string, string?> { ["id"] = userId };
        string name;
        // a realm with no "user" query has the project desk's own rule: what the user may see comes from their profile
        if (catalog.Realm(report.Realm)?.User is not { } userSql)
        {
            var who = await new Key1Data(db, "mail").UserAsync(userId, ct) ?? throw new InvalidOperationException("the user is no longer there");
            (name, values["admin"], values["group"]) = (who.FirstName, who.IsAdmin, who.GroupId);
        }
        else
        {
            var user = await Read("report user", report.Realm, userSql, values, "mail", ct);
            var found = user.Rows.FirstOrDefault() ?? throw new InvalidOperationException("the user is no longer active");
            name = found.GetValueOrDefault("first_name")?.Trim() ?? "";
        }

        var tables = new List<ReportTable>();
        foreach (var section in report.Sections)
        {
            var result = await Read($"report {report.Key}", report.Realm, section.Sql, values, "mail", ct);
            tables.Add(new ReportTable(section.Heading, result.Columns, result.Rows, result.Truncated));
        }
        // a first name stored all in small letters is written with a capital
        if (name == name.ToLowerInvariant())
            name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name);
        return (name.Length > 0 ? name : "you", tables);
    }

    private async Task<QueryResult> Read(string what, string connection, string sql, Dictionary<string, string?> values, string tag, CancellationToken ct)
    {
        var result = await db.QueryAsync(new DataQuery(what, connection, sql, MaxRows: MaxRows, TimeoutSeconds: 30, MaxCellChars: 500), values, tag, ct);
        return result.Ok ? result : throw new LookupFailedException($"{what} failed: {result.Error}");
    }
}
