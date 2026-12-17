using System.Globalization;
using IVRAgent.Application.Abstractions;
using IVRAgent.Application.Options;
using IVRAgent.Voice.Engine.Key1;
using IVRAgent.Voice.Mail;
using Microsoft.Extensions.Options;

namespace IVRAgent.Voice.Issues;

using Row = IReadOnlyDictionary<string, string?>;

// something the caller can pick by name: Said is how the agent says it, Stored how the database holds it
public sealed record Choice(string Id, string Said, string Stored);

// Everything a reported issue needs outside the talk: who may do what, the lists, the new row in the client's database, and the queue of mails to the
// support team and, once that has gone, to the caller (dbo.IssueReport in the agent's database). The only write to a client database is that one INSERT, on its own connection.
public sealed class IssueDesk(IDataAccess db, IMailSender sender, IOptionsMonitor<MailOptions> options, IssueCatalog catalog, Func<string, bool> hasConnection,
    ILogger<IssueDesk> logger, MailLayout? layout = null)
{
    // one mail is tried at once, then 5 and 30 minutes after that first try (the waits between, in minutes); after the last one it is given up
    private static readonly int[] Waits = [5, 25];
    private static int MaxAttempts => Waits.Length + 1;
    private MailOptions Settings => options.CurrentValue;
    private string Table => SqlGuard.QuoteTable(Settings.IssueTable);

    public IssueCatalog Catalog => catalog;

    // the list of issues must be there before anything is taken from a caller
    private bool Records => SqlGuard.IsTableName(Settings.IssueTable);
    public bool CanMail(string realm) => Records && catalog.Realm(realm) is not null && Settings.SupportAccountFor(realm) is not null;
    public bool CanCreate(string realm) => Records && catalog.Realm(realm)?.Project is { } project && hasConnection(project.Connection);
    public bool Ready(string realm) => CanMail(realm) || CanCreate(realm);
    public bool AnyMail => catalog.Realms.Any(r => CanMail(r.Name));

    public async Task<bool> AllowedAsync(string realm, string userId, string tag, CancellationToken ct) =>
        (await Read("issue rights", realm, catalog.Realm(realm)!.Project!.Allowed, new() { ["id"] = userId }, tag, ct)).Count > 0;

    public async Task<IReadOnlyList<Choice>> ChoicesAsync(string realm, IssueStep step, string projectId, string tag, CancellationToken ct) =>
        (await Read("issue choices", realm, step.List, new() { ["project"] = projectId }, tag, ct, max: 100))
        .Select(r => new Choice(r["id"]!, (r["name"] ?? "").Trim(), (r["name"] ?? "").Trim())).Where(c => c.Said.Length > 0).ToList();

    public async Task<bool> OverLimitAsync(string userId, string tag, CancellationToken ct)
    {
        var rows = await Read("issues today", Settings.Connection,
            $"SELECT COUNT(*) AS n FROM {Table} WHERE UserId = @id AND Status <> 'failed' AND CreatedUtc > DATEADD(hour, -24, SYSUTCDATETIME())",
            new() { ["id"] = userId }, tag, ct);
        return int.TryParse(rows.FirstOrDefault()?.GetValueOrDefault("n"), out var n) && n >= Settings.DailyLimit;
    }

    private Task<InsertResult> Record(Guid id, string realm, string userId, string callSid, string kind, string? level, string? project, string description,
        string status, string tag, CancellationToken ct) =>
        db.InsertAsync(Settings.Connection, Settings.IssueTable, new Dictionary<string, object?>
        {
            ["IssueId"] = id, ["CallSid"] = callSid, ["Realm"] = realm, ["UserId"] = userId, ["Kind"] = kind, ["Level"] = level, ["Project"] = project,
            ["Description"] = description, ["Status"] = status,
        }, tag, ct);

    // a confirmation to the caller goes by the same rule as a report: the realm's account, and a test address or real callers switched on
    private bool MailsCallers(string realm) => Settings.AccountFor(realm) is not null;

    // the part after the @ of the address the confirmation will go to, which is what may be said; null when the caller gets none
    public async Task<string?> CallerDomainAsync(string realm, string userId, string tag, CancellationToken ct)
    {
        if (!MailsCallers(realm))
            return null;
        try
        {
            var email = Address(await Reporter(realm, userId, tag, ct));
            return email is null ? null : email[(email.IndexOf('@') + 1)..];
        }
        catch (LookupFailedException ex)
        {
            logger.LogWarning("ISSUE [{Tag}] the caller's address could not be read: {Error}", tag, ex.Message);
            return null;
        }
    }

    private async Task<Row?> Reporter(string realm, string userId, string tag, CancellationToken ct) =>
        (await Read("reporter", realm, catalog.Realm(realm)!.Reporter, new() { ["id"] = userId }, tag, ct)).FirstOrDefault();

    // exactly one plain address
    private static string? Address(Row? who) =>
        who?.GetValueOrDefault("email")?.Trim() is { Length: > 3 } email && email.IndexOf('@') > 0 && email.IndexOfAny([' ', ';', ',']) < 0 ? email : null;

    // the reference number; 0 when it could not be read
    private async Task<int> RefAsync(Guid id, string tag, CancellationToken ct)
    {
        try
        {
            var rows = await Read("issue reference", Settings.Connection, $"SELECT RefNo AS n FROM {Table} WHERE IssueId = @id", new() { ["id"] = id.ToString() }, tag, ct);
            return int.TryParse(rows.FirstOrDefault()?.GetValueOrDefault("n"), out var n) ? n : 0;
        }
        catch (LookupFailedException ex)
        {
            logger.LogWarning("ISSUE [{Tag}] the reference number could not be read: {Error}", tag, ex.Message);
            return 0;
        }
    }

    // the problem's reference number; 0 when it was saved but the number could not be read; null when it was not saved
    public async Task<int?> QueueSupportAsync(string realm, string userId, string callSid, string level, string description, string tag, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var saved = await Record(id, realm, userId, callSid, "app", level, null, description, "queued", tag, ct);
        if (saved.Ok)
            return await RefAsync(id, tag, ct);
        logger.LogError("ISSUE [{Tag}] the problem could not be saved: {Error}", tag, saved.Error);
        return null;
    }

    // the new issue's number; 0 when it was created but the number could not be read; null when nothing was created
    public async Task<int?> CreateAsync(string realm, string userId, string callSid, Choice project, string description, bool safety,
        IReadOnlyList<(IssueStep Step, Choice Pick)> picks, string tag, CancellationToken ct)
    {
        var how = catalog.Realm(realm)!.Project!;
        var id = Guid.NewGuid();
        // noted first: without the agent's own record nothing is written to the client's database
        if (!(await Record(id, realm, userId, callSid, "project", null, project.Stored, description, "creating", tag, ct)).Ok)
            return null;

        var row = new Dictionary<string, object?>
        {
            [how.Columns["project"]] = int.Parse(project.Id, CultureInfo.InvariantCulture),
            [how.Columns["description"]] = description,
            [how.Columns["user"]] = Guid.Parse(userId),
        };
        if (how.Columns.TryGetValue("safety", out var flag))
            row[flag] = safety;
        foreach (var (column, value) in how.Fixed)
            row[column] = value;
        foreach (var (step, pick) in picks)
            row[step.Column] = int.Parse(pick.Id, CultureInfo.InvariantCulture);

        var created = await db.InsertAsync(how.Connection, how.Table, row, tag, ct);
        if (!created.Ok)
        {
            logger.LogError("ISSUE [{Tag}] the issue could not be created: {Error}", tag, created.Error);
            await Change(id, "creating", new() { ["Status"] = "failed", ["Error"] = Cut(created.Error ?? "", 500) }, ct);
            return null;
        }

        var number = 0;
        try
        {
            var found = await Read("new issue", realm, how.Find, new() { ["project"] = project.Id, ["user"] = userId, ["description"] = description }, tag, ct);
            int.TryParse(found.FirstOrDefault()?.GetValueOrDefault("id"), out number);
        }
        catch (LookupFailedException ex)
        {
            logger.LogWarning("ISSUE [{Tag}] the new issue's number could not be read: {Error}", tag, ex.Message);
        }
        await Change(id, "creating", new() { ["Status"] = "created", ["IssueNumber"] = number == 0 ? null : number, ["CallerStatus"] = MailsCallers(realm) ? "queued" : null }, ct);
        return number;
    }

    // ---- the background sender ----

    // a mail that was being sent when the app stopped may or may not have gone: it is not sent twice
    public async Task<UpdateResult> CloseInterruptedAsync(CancellationToken ct)
    {
        var support = await Close("Status");
        await Close("CallerStatus");
        await Close("AlertStatus");
        return support;

        Task<UpdateResult> Close(string column) => db.UpdateWhereAsync(Settings.Connection, Settings.IssueTable,
            new Dictionary<string, object?> { [column] = "failed", ["Error"] = "the app stopped while sending" },
            new Dictionary<string, object?> { [column] = "sending" }, "mail", ct);
    }

    public async Task SendPendingAsync(CancellationToken ct)
    {
        foreach (var row in await Due("Status", "NextTryUtc", "Attempts", ct))
            await SendOneAsync(row, ct);
        foreach (var row in await Due("CallerStatus", "CallerNextTryUtc", "CallerAttempts", ct))
            await SendCallerAsync(row, ct);
        foreach (var row in await Due("AlertStatus", "AlertNextTryUtc", "AlertAttempts", ct))
            await SendAlertAsync(row, ct);
    }

    private Task<IReadOnlyList<Row>> Due(string status, string next, string attempts, CancellationToken ct) =>
        Read("issue mail due", Settings.Connection,
            $"SELECT TOP (10) CONVERT(varchar(36), IssueId) AS id, Realm AS realm, UserId AS user_id, CallSid AS call_sid, Kind AS kind, Level AS level, Project AS project, " +
            $"Description AS description, IssueNumber AS number, RefNo AS ref, Status AS state, CONVERT(varchar(19), CreatedUtc, 120) AS created, {attempts} AS attempts FROM {Table} " +
            $"WHERE {status} = 'queued' AND ({next} IS NULL OR {next} <= SYSUTCDATETIME()) ORDER BY CreatedUtc", [], "mail", ct, max: 10, cell: 2000);

    private static string Reference(IssueRealm realm, Row row) => realm.Prefix.Length > 0 ? $"{realm.Prefix}-{row["ref"]}" : row["ref"]!;

    private static string Reported(Row row) =>
        DateTime.Parse(row["created"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
            .ToString("MMMM d, yyyy h:mm tt 'UTC'", CultureInfo.InvariantCulture);

    private Task<string?> Send(MailAccount account, string to, string subject, Notice notice, CancellationToken ct)
    {
        var mail = (layout ?? new MailLayout("", () => account.FromName)).Write(notice);
        return sender.SendAsync(account, new MailMessageToSend(to, subject, mail.Text, "", [], mail.Html, mail.Logo), ct);
    }

    private async Task SendOneAsync(Row row, CancellationToken ct)
    {
        var id = Guid.Parse(row["id"]!);
        if ((await Change(id, "queued", new() { ["Status"] = "sending" }, ct)).Rows == 0)
            return;
        var attempts = int.Parse(row["attempts"]!, CultureInfo.InvariantCulture) + 1;
        string? error, to = null;
        try
        {
            var realm = catalog.Realm(row["realm"]!) ?? throw new InvalidOperationException("the realm is not there");
            var account = Settings.SupportAccountFor(realm.Name) ?? throw new InvalidOperationException("mail is not set up for " + realm.Name);
            var who = await Reporter(realm.Name, row["user_id"]!, "mail", ct);
            to = Settings.RedirectAllTo.Length > 0 ? Settings.RedirectAllTo : string.Join(",", Settings.SupportTo);
            var level = (row["level"] ?? "").ToUpperInvariant();
            var reference = Reference(realm, row);
            var notice = new Notice("New problem reported by phone", $"{reference} · {realm.App}", row["level"] ?? "brand",
                [$"A problem with {realm.App} was reported by phone. Please review and take the necessary action."],
                [new("Reference", reference), new("Level", level, row["level"]), new("Reported by", $"{who?.GetValueOrDefault("name")} ({who?.GetValueOrDefault("email")})"),
                    new("When", Reported(row)), new("Call", row["call_sid"] ?? "")],
                row["description"], null, "You received this because a problem was reported on a phone call.");
            error = await Send(account, to, $"[{level}] [{reference}] {realm.App} problem reported by phone", notice, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex.Message;
        }

        if (error is null)
        {
            logger.LogInformation("ISSUE mail to the support team sent");
            // only now is the caller told that the team has it
            await Change(id, "sending", new()
            {
                ["Status"] = "sent", ["SentUtc"] = DateTime.UtcNow, ["Attempts"] = attempts, ["ToEmail"] = Cut(to!, 512), ["Error"] = null,
                ["CallerStatus"] = MailsCallers(row["realm"]!) ? "queued" : null,
            }, ct);
            return;
        }
        logger.LogWarning("ISSUE mail was not sent (attempt {Attempt}): {Error}", attempts, error);
        var givenUp = attempts >= MaxAttempts;
        var changes = new Dictionary<string, object?>
        {
            ["Status"] = givenUp ? "failed" : "queued", ["Attempts"] = attempts, ["NextTryUtc"] = Next(attempts), ["Error"] = Cut(error, 500),
        };
        // given up: somebody is told to pass it on, and the caller is told that it did not arrive
        if (givenUp)
        {
            logger.LogError("ISSUE mail to the support team given up after {Attempts} tries", attempts);
            changes["AlertStatus"] = "queued";
            changes["CallerStatus"] = MailsCallers(row["realm"]!) ? "queued" : null;
        }
        await Change(id, "sending", changes, ct);
    }

    private static DateTime Next(int attempts) => DateTime.UtcNow.AddMinutes(Waits[Math.Min(attempts, Waits.Length) - 1]);

    // to a person who can pass the report on by hand. It is tried first from another application's mail account, in case only this one's is broken
    private async Task SendAlertAsync(Row row, CancellationToken ct)
    {
        var id = Guid.Parse(row["id"]!);
        if ((await ChangeAlert(id, "queued", new() { ["AlertStatus"] = "sending" }, ct)).Rows == 0)
            return;
        var attempts = int.Parse(row["attempts"]!, CultureInfo.InvariantCulture) + 1;
        string? error;
        try
        {
            var realm = catalog.Realm(row["realm"]!) ?? throw new InvalidOperationException("the realm is not there");
            var people = Settings.AlertTo.Count > 0 ? Settings.AlertTo : Settings.SupportTo;
            var to = Settings.RedirectAllTo.Length > 0 ? Settings.RedirectAllTo : string.Join(",", people);
            var accounts = catalog.Realms.OrderBy(r => r.Name == realm.Name).Select(r => Settings.Accounts.GetValueOrDefault(r.Name))
                .Where(a => a is { Host.Length: > 0, From.Length: > 0, Password.Length: > 0 }).ToList();
            if (to.Length == 0 || accounts.Count == 0)
                throw new InvalidOperationException("there is nobody to alert or no account to send with");
            var who = await Reporter(realm.Name, row["user_id"]!, "mail", ct);
            var reference = Reference(realm, row);
            var notice = new Notice("A report could not be sent to support", $"{reference} · {realm.App}", "high",
                [$"A problem with {realm.App} was reported by phone, but the mail to the support team failed {MaxAttempts} times. Please pass it on."],
                [new("Reference", reference), new("Level", (row["level"] ?? "").ToUpperInvariant(), row["level"]),
                    new("Reported by", $"{who?.GetValueOrDefault("name")} ({who?.GetValueOrDefault("email")})"), new("When", Reported(row)), new("Call", row["call_sid"] ?? "")],
                row["description"], "The report is saved. Check the mail settings of this application.", "You received this because a report could not be delivered.");
            error = await Send(accounts[(attempts - 1) % accounts.Count]!, to, $"[NOT SENT] [{reference}] {realm.App} problem did not reach support", notice, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex.Message;
        }

        if (error is null)
        {
            logger.LogInformation("ISSUE alert mail sent");
            await ChangeAlert(id, "sending", new() { ["AlertStatus"] = "sent", ["AlertAttempts"] = attempts }, ct);
            return;
        }
        logger.LogWarning("ISSUE alert mail was not sent (attempt {Attempt}): {Error}", attempts, error);
        await ChangeAlert(id, "sending", new()
        {
            ["AlertStatus"] = attempts >= MaxAttempts ? "failed" : "queued", ["AlertAttempts"] = attempts, ["AlertNextTryUtc"] = Next(attempts),
        }, ct);
    }

    private Task<UpdateResult> ChangeAlert(Guid id, string from, Dictionary<string, object?> set, CancellationToken ct) =>
        db.UpdateWhereAsync(Settings.Connection, Settings.IssueTable, set, new Dictionary<string, object?> { ["IssueId"] = id, ["AlertStatus"] = from }, "mail", ct);

    private async Task SendCallerAsync(Row row, CancellationToken ct)
    {
        var id = Guid.Parse(row["id"]!);
        if ((await ChangeCaller(id, "queued", new() { ["CallerStatus"] = "sending" }, ct)).Rows == 0)
            return;
        var attempts = int.Parse(row["attempts"]!, CultureInfo.InvariantCulture) + 1;
        string? error;
        try
        {
            var realm = catalog.Realm(row["realm"]!) ?? throw new InvalidOperationException("the realm is not there");
            var account = Settings.AccountFor(realm.Name) ?? throw new InvalidOperationException("mail is not set up for " + realm.Name);
            var who = await Reporter(realm.Name, row["user_id"]!, "mail", ct);
            var address = Address(who) ?? throw new InvalidOperationException("there is no email address on file");
            var to = Settings.RedirectAllTo.Length > 0 ? Settings.RedirectAllTo : address;
            var name = who?.GetValueOrDefault("name")?.Trim() ?? "";
            // a name stored all in small letters is written with a capital
            if (name == name.ToLowerInvariant())
                name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name);
            var hello = name.Length > 0 ? $"Hello {name}," : "Hello,";
            var (subject, notice) = row["kind"] == "project" ? Created(realm, row, hello) : row["state"] == "failed" ? NotSent(realm, row, hello) : Received(realm, row, hello);
            error = await Send(account, to, subject, notice, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex.Message;
        }

        if (error is null)
        {
            logger.LogInformation("ISSUE confirmation mail to the caller sent");
            await ChangeCaller(id, "sending", new() { ["CallerStatus"] = "sent", ["CallerSentUtc"] = DateTime.UtcNow, ["CallerAttempts"] = attempts }, ct);
            return;
        }
        logger.LogWarning("ISSUE confirmation mail to the caller was not sent (attempt {Attempt}): {Error}", attempts, error);
        await ChangeCaller(id, "sending", new()
        {
            ["CallerStatus"] = attempts >= MaxAttempts ? "failed" : "queued", ["CallerAttempts"] = attempts,
            ["CallerNextTryUtc"] = Next(attempts), ["Error"] = Cut(error, 500),
        }, ct);
    }

    private static (string, Notice) Received(IssueRealm realm, Row row, string hello)
    {
        var reference = Reference(realm, row);
        return ($"[{reference}] We've received your {realm.App} problem report", new Notice("We've received your problem report", $"{reference} · {realm.App}", "brand",
            [hello, $"The problem you reported by phone has been sent to the {realm.App} support team."],
            [new("Reference", reference), new("Level", (row["level"] ?? "").ToUpperInvariant(), row["level"]), new("Application", realm.App), new("Reported", Reported(row))],
            row["description"],
            $"If you contact support about this, please quote {reference}. If the words above are not what you meant, tell support and quote the same reference.",
            "You received this because a problem was reported on a phone call."));
    }

    // the support mail was given up: the caller must not go on believing that the team has it
    private static (string, Notice) NotSent(IssueRealm realm, Row row, string hello)
    {
        var reference = Reference(realm, row);
        return ($"[{reference}] Your {realm.App} problem report has not reached support", new Notice("Your report has not reached support", $"{reference} · {realm.App}", "high",
            [hello, $"We tried several times to send the problem you reported by phone to the {realm.App} support team, and it did not go through."],
            [new("Reference", reference), new("Level", (row["level"] ?? "").ToUpperInvariant(), row["level"]), new("Application", realm.App), new("Reported", Reported(row))],
            row["description"], $"Please contact the {realm.App} support team yourself and quote {reference}. Your report is saved.",
            "You received this because a problem was reported on a phone call."));
    }

    // a project issue already has its own number in the application
    private static (string, Notice) Created(IssueRealm realm, Row row, string hello)
    {
        var (number, project) = (row["number"], row["project"] ?? "");
        var known = !string.IsNullOrEmpty(number);
        List<NoticeRow> rows = [new("Project", project), new("Application", realm.App), new("Created", Reported(row))];
        if (known)
            rows.Insert(0, new("Issue number", number!));
        return ($"{(known ? $"[Issue {number}] " : "")}Your new {realm.App} issue has been created",
            new Notice("Your issue has been created", known ? $"Issue {number} · {project}" : project, "brand",
                [hello, $"The issue you reported by phone has been added in {realm.App}."], rows, row["description"],
                "If the words above are not what you meant, please correct the issue in the application.",
                "You received this because an issue was created on a phone call."));
    }

    private Task<UpdateResult> ChangeCaller(Guid id, string from, Dictionary<string, object?> set, CancellationToken ct) =>
        db.UpdateWhereAsync(Settings.Connection, Settings.IssueTable, set, new Dictionary<string, object?> { ["IssueId"] = id, ["CallerStatus"] = from }, "mail", ct);

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;

    private Task<UpdateResult> Change(Guid id, string from, Dictionary<string, object?> set, CancellationToken ct) =>
        db.UpdateWhereAsync(Settings.Connection, Settings.IssueTable, set, new Dictionary<string, object?> { ["IssueId"] = id, ["Status"] = from }, "mail", ct);

    private async Task<IReadOnlyList<Row>> Read(string what, string connection, string sql, Dictionary<string, string?> values, string tag, CancellationToken ct,
        int max = 5, int cell = 300)
    {
        var result = await db.QueryAsync(new DataQuery(what, connection, sql, MaxRows: max, TimeoutSeconds: 15, MaxCellChars: cell), values, tag, ct);
        return result.Ok ? result.Rows : throw new LookupFailedException($"{what} failed: {result.Error}");
    }
}
