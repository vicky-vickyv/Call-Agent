using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Voice.Engine.Key1;

using Row = IReadOnlyDictionary<string, string?>;

public sealed class LookupFailedException(string message) : Exception(message);

public sealed record Caller(string UserId, string FirstName, string GroupId, string IsAdmin);

public sealed record Project(string Id, string Name, DateTime? Started, int Equipment, int WithLevel, int Assets, int Tests, int Signed, int OpenIssues,
    string Status = "", string Full = "")
{
    // the name as stored, which a caller may also say; Name is the short one that is spoken
    public string Stored => Full.Length > 0 ? Full : Name;
}

// Every read Key 1 makes. All of them are read-only, take the caller's words only as parameters, and carry the same permission rule.
public sealed class Key1Data(IDataAccess db, string tag)
{
    private const int Tries = 3;
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromMilliseconds(500);
    public List<string> Reads { get; } = []; // what was read this turn, for the trail
    private IReadOnlyDictionary<string, string> _short = new Dictionary<string, string>(); // each project's stored name to its spoken one

    // a caller sees a project only if they are an administrator or their user group is on it
    private const string Mine =
        "ISNULL(p.bArchive, 0) = 0 AND (@admin = 1 OR p.lProjectID IN (SELECT g.lProjectID FROM dbo.tblProjectUserGroups g WHERE g.lUserGroupID = @group)) " +
        "AND (@project = 0 OR p.lProjectID = @project)";

    private const string EquipmentName =
        "LTRIM(RTRIM(REPLACE(REPLACE(CASE WHEN CHARINDEX(' : ', e.sName) > 0 THEN LEFT(e.sName, CHARINDEX(' : ', e.sName) - 1) ELSE e.sName END, '_', ' '), '-', ' ')))";

    private const string Tests =
        "(SELECT 'equipment' AS kind, s.lProjectID, s.lPLevelID, d.dSigned FROM dbo.tblTestData d JOIN dbo.tblProjectScripts s ON s.lProjectScriptID = d.lProjectScriptID " +
        "UNION ALL SELECT 'asset', s.lProjectID, s.lPLevelID, d.dSigned FROM dbo.tblAssetTestData d JOIN dbo.tblProjectScripts s ON s.lProjectScriptID = d.lProjectScriptID)";

    public async Task<Caller?> RecogniseAsync(string number, CancellationToken ct)
    {
        var digits = new string(number.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length < 10)
            return null;
        var found = await Run("Data", "SELECT TOP (2) a.ProjectsUserId AS user_id FROM dbo.CallerAccess a WHERE a.IsActive = 1 AND a.Realm = 'Projects' AND a.Last10 = @last10",
            new() { ["last10"] = digits[^10..] }, ct);
        // one number, one person: two matches identify nobody
        if (found.Count != 1 || found[0]["user_id"] is not { Length: > 0 } id)
            return null;
        return await UserAsync(id, ct);
    }

    // name, group and role of a user already known by their number
    public async Task<Caller?> UserAsync(string id, CancellationToken ct)
    {
        var user = await Run("Projects", Recognise, new() { ["id"] = id }, ct);
        return user.Count == 0 ? null : new Caller(id, user[0]["first_name"] ?? "", user[0]["user_group_id"] ?? "0", user[0]["is_admin"] ?? "0");
    }

    public async Task<IReadOnlyList<Project>> ProjectsAsync(Caller who, CancellationToken ct)
    {
        var rows = await Scoped(who, 0,
            "SELECT p.lProjectID AS id, p.sProjectID AS project_name, p.dStartDate AS started, " +
            "(SELECT s.ProjectStatus FROM dbo.tblProjectStatus s WHERE s.lProjectStatusID = p.lProjectStatusID) AS status, " +
            "(SELECT COUNT(*) FROM dbo.tblProjectEquipment e WHERE e.lProjectID = p.lProjectID) AS equipment, " +
            "(SELECT COUNT(*) FROM dbo.tblProjectEquipment e JOIN dbo.tblProjectLevels l ON l.lPLevelID = e.CurrentLevel WHERE e.lProjectID = p.lProjectID) AS with_level, " +
            "(SELECT COUNT(*) FROM dbo.Assets a WHERE a.ProjectID = p.lProjectID AND a.IsActive = 1) AS assets, " +
            "(SELECT COUNT(*) FROM " + Tests + " t WHERE t.lProjectID = p.lProjectID) AS tests, " +
            "(SELECT COUNT(*) FROM " + Tests + " t WHERE t.lProjectID = p.lProjectID AND t.dSigned IS NOT NULL) AS signed, " +
            "(SELECT COUNT(*) FROM dbo.tblDeficiency i JOIN dbo.tblDeficiencyStatus s ON s.DeficiencyStatusID = i.DeficiencyStatusID " +
            "WHERE i.lProjectID = p.lProjectID AND s.Description = 'Open') AS open_issues " +
            "FROM dbo.tblProjects p WHERE " + Mine + " ORDER BY p.sProjectID", [], ct);
        // "name" is also the column of a piece's name, so it was cased for speech: the project's own is read from "project_name"
        _short = SpokenNames.Projects(rows.Select(r => r.GetValueOrDefault("project_name") ?? r["name"] ?? "").ToList());
        return rows.Select(r =>
        {
            var full = r.GetValueOrDefault("project_name") ?? r["name"] ?? "";
            return new Project(r["id"]!, _short.GetValueOrDefault(full, full), DateTime.TryParse(r["started"], out var d) ? d : null,
                N(r, "equipment"), N(r, "with_level"), N(r, "assets"), N(r, "tests"), N(r, "signed"), N(r, "open_issues"), r.GetValueOrDefault("status")?.Trim() ?? "", full);
        }).ToList();
    }

    // the kinds of equipment and of assets on the caller's projects, for the model to pick from
    public Task<IReadOnlyList<Row>> CategoriesAsync(Caller who, CancellationToken ct) =>
        Scoped(who, 0,
            "SELECT 'Equipment' AS what, c.sCategory AS name FROM dbo.tblProjectEquipment e JOIN dbo.tblProjects p ON p.lProjectID = e.lProjectID " +
            "JOIN dbo.tblClientEquipmentCategories c ON c.lCEquipmentCategoryID = e.lPECategoryID WHERE " + Mine + " GROUP BY c.sCategory " +
            "UNION ALL SELECT 'Asset', c.Category FROM dbo.Assets a JOIN dbo.tblProjects p ON p.lProjectID = a.ProjectID " +
            "JOIN dbo.AssetCategory c ON c.AssetCategoryID = a.AssetCategoryID WHERE a.IsActive = 1 AND " + Mine + " GROUP BY c.Category", [], ct);

    // up to three rows from "skip", each carrying "matches": how many there are in all
    public Task<IReadOnlyList<Row>> EquipmentAsync(Caller who, string project, string type, string state, int level, int month, Period? when, int skip,
        CancellationToken ct, bool newest = false) =>
        Scoped(who, int.Parse(project),
            // the three pieces are picked first, so their assets and tests are counted for three rows and not for thousands
            "SELECT x.id, x.name, x.tag, x.model, x.level, x.project, x.added, " +
            "(SELECT COUNT(*) FROM dbo.Assets a WHERE a.lProjectEquipmentID = x.id AND a.IsActive = 1) AS assets, " +
            "(SELECT COUNT(*) FROM dbo.tblTestData d WHERE d.lPEquipmentID = x.id) + " +
            "(SELECT COUNT(*) FROM dbo.tblAssetTestData d JOIN dbo.Assets a ON a.AssetID = d.AssetID WHERE a.lProjectEquipmentID = x.id) AS tests, x.matches " +
            "FROM (SELECT e.lProjectEquipmentID AS id, " + EquipmentName + " AS name, e.sTag AS tag, e.sModel AS model, l.sLevel AS level, " +
            "p.sProjectID AS project, e.datCreated AS added, COUNT(*) OVER () AS matches " +
            "FROM " + Pieces + " WHERE " + Mine + PieceFilters + HavingAssets(state) +
            (newest ? " ORDER BY e.datCreated DESC, e.lProjectEquipmentID DESC" : " ORDER BY name, e.sTag") + " OFFSET CAST(@skip AS int) ROWS FETCH NEXT 3 ROWS ONLY) x " +
            (newest ? "ORDER BY x.added DESC, x.id DESC" : "ORDER BY x.name, x.tag") + InOrder(state),
            Dated(when, new() { ["type"] = type, ["state"] = state, ["level"] = level.ToString(), ["month"] = month.ToString(), ["skip"] = skip.ToString() }), ct);

    // one particular piece, by its tag or name with spaces, dashes and dots ignored: "ATS 23" finds BP-B1-52.00-ELE-ATS23.
    // "rank" 0 is the tag itself, 1 a tag that ends with it, 2 anything else that holds it.
    public Task<IReadOnlyList<Row>> FindAsync(Caller who, string project, string text, CancellationToken ct) =>
        Scoped(who, int.Parse(project),
            "SELECT x.id, x.name, x.tag, x.model, x.level, x.project, x.added, x.rank, " +
            "(SELECT COUNT(*) FROM dbo.Assets a WHERE a.lProjectEquipmentID = x.id AND a.IsActive = 1) AS assets, " +
            "(SELECT COUNT(*) FROM dbo.tblTestData d WHERE d.lPEquipmentID = x.id) + " +
            "(SELECT COUNT(*) FROM dbo.tblAssetTestData d JOIN dbo.Assets a ON a.AssetID = d.AssetID WHERE a.lProjectEquipmentID = x.id) AS tests, x.matches " +
            "FROM (SELECT e.lProjectEquipmentID AS id, " + EquipmentName + " AS name, e.sTag AS tag, e.sModel AS model, l.sLevel AS level, " +
            "p.sProjectID AS project, e.datCreated AS added, COUNT(*) OVER () AS matches, " +
            "CASE WHEN " + SquashedTag + " = @text THEN 0 WHEN " + SquashedTag + " LIKE '%' + @text THEN 1 ELSE 2 END AS rank " +
            "FROM " + Pieces + " WHERE " + Mine + " AND (" + SquashedTag + " LIKE '%' + @text + '%' OR " + SquashedName + " LIKE '%' + @text + '%') " +
            "ORDER BY rank, name, e.sTag OFFSET 0 ROWS FETCH NEXT 3 ROWS ONLY) x ORDER BY x.rank, x.name, x.tag",
            new() { ["text"] = text }, ct);

    private const string SquashedTag = "REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(e.sTag, ''), ' ', ''), '-', ''), '_', ''), '.', '')";
    private const string SquashedName = "REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(e.sName, ''), ' ', ''), '-', ''), '_', ''), '.', '')";

    public Task<IReadOnlyList<Row>> AssetsAsync(Caller who, string project, string type, int month, Period? when, int skip, CancellationToken ct) =>
        Scoped(who, int.Parse(project),
            // one line for each name, with how many carry it: a project holds hundreds of assets with the same name
            "SELECT a.Description AS name, p.sProjectID AS project, c.Category AS category, MAX(a.CreatedDate) AS added, COUNT(*) AS copies, " +
            "SUM(COUNT(*)) OVER () AS matches, COUNT(*) OVER () AS names " +
            "FROM " + AssetRows + " WHERE " + Mine + AssetFilters + " GROUP BY a.Description, p.sProjectID, c.Category " +
            "ORDER BY MAX(a.CreatedDate) DESC, MAX(a.AssetID) DESC OFFSET CAST(@skip AS int) ROWS FETCH NEXT 3 ROWS ONLY",
            Dated(when, new() { ["type"] = type, ["month"] = month.ToString(), ["skip"] = skip.ToString() }), ct);

    // kind: "equipment" or "asset" for only those tests, empty for both
    public Task<IReadOnlyList<Row>> TestsByLevelAsync(Caller who, string project, CancellationToken ct, string kind = "") =>
        Scoped(who, int.Parse(project),
            "SELECT COALESCE(l.sLevel, 'no level') AS level, COUNT(*) AS tests, COUNT(t.dSigned) AS signed " +
            "FROM " + Tests + " t JOIN dbo.tblProjects p ON p.lProjectID = t.lProjectID LEFT JOIN dbo.tblProjectLevels l ON l.lPLevelID = t.lPLevelID " +
            "WHERE " + Mine + " AND (@kind = '' OR t.kind = @kind) GROUP BY COALESCE(l.sLevel, 'no level') ORDER BY level", new() { ["kind"] = kind }, ct);

    // the tests of one piece of equipment and of its assets, by level
    public Task<IReadOnlyList<Row>> PieceTestsAsync(Caller who, string piece, CancellationToken ct) =>
        Scoped(who, 0,
            "SELECT COALESCE(l.sLevel, 'no level') AS level, COUNT(*) AS tests, COUNT(t.dSigned) AS signed FROM " +
            "(SELECT d.lPEquipmentID AS piece, s.lPLevelID, d.dSigned FROM dbo.tblTestData d JOIN dbo.tblProjectScripts s ON s.lProjectScriptID = d.lProjectScriptID " +
            "WHERE d.lPEquipmentID = CAST(@piece AS int) " +
            "UNION ALL SELECT a.lProjectEquipmentID, s.lPLevelID, d.dSigned FROM dbo.tblAssetTestData d JOIN dbo.Assets a ON a.AssetID = d.AssetID " +
            "JOIN dbo.tblProjectScripts s ON s.lProjectScriptID = d.lProjectScriptID WHERE a.lProjectEquipmentID = CAST(@piece AS int)) t " +
            "JOIN dbo.tblProjectEquipment e ON e.lProjectEquipmentID = t.piece JOIN dbo.tblProjects p ON p.lProjectID = e.lProjectID " +
            "LEFT JOIN dbo.tblProjectLevels l ON l.lPLevelID = t.lPLevelID WHERE " + Mine + " GROUP BY COALESCE(l.sLevel, 'no level') ORDER BY level",
            new() { ["piece"] = piece }, ct);

    // the newest issues. status: Open, Closed, Pending Verification, or empty for all. A month or a period is the day the issue was raised
    public Task<IReadOnlyList<Row>> IssuesAsync(Caller who, string project, string status, int month, Period? when, CancellationToken ct) =>
        Scoped(who, int.Parse(project),
            "SELECT TOP (3) i.DeficiencyDescription AS issue, p.sProjectID AS project, " + EquipmentName + " AS equipment, i.datIssueInitiated AS raised, " +
            "s.Description AS status, k.Description AS category, i.datResolvedBy AS resolve_by, COUNT(*) OVER () AS matches " +
            "FROM " + IssueRows + " LEFT JOIN dbo.tblDeficiencyCategory k ON k.DeficiencyCategoryID = i.lCategoryID " +
            "LEFT JOIN dbo.tblProjectEquipment e ON e.lProjectEquipmentID = i.EquipID AND e.lProjectID = i.lProjectID " +
            "WHERE " + Mine + " AND (@status = '' OR s.Description = @status)" + IssueDates + " ORDER BY i.datIssueInitiated DESC",
            Dated(when, new() { ["status"] = status, ["month"] = month.ToString() }), ct);

    // how many issues have each status
    public Task<IReadOnlyList<Row>> IssueStatusesAsync(Caller who, string project, int month, Period? when, CancellationToken ct) =>
        Scoped(who, int.Parse(project),
            "SELECT COALESCE(s.Description, 'no status') AS label, COUNT(*) AS n FROM " + IssueRows + " WHERE " + Mine + IssueDates +
            " GROUP BY COALESCE(s.Description, 'no status') ORDER BY label",
            Dated(when, new() { ["month"] = month.ToString() }), ct);

    private const string IssueRows =
        "dbo.tblDeficiency i JOIN dbo.tblProjects p ON p.lProjectID = i.lProjectID LEFT JOIN dbo.tblDeficiencyStatus s ON s.DeficiencyStatusID = i.DeficiencyStatusID";

    private const string IssueDates =
        " AND (@month = 0 OR MONTH(i.datIssueInitiated) = @month) " +
        "AND (@from = '' OR i.datIssueInitiated >= CONVERT(datetime, NULLIF(@from, ''), 112)) AND (@to = '' OR i.datIssueInitiated < CONVERT(datetime, NULLIF(@to, ''), 112))";

    // Groups come in name or date order, never by size: Key 1 counts, it does not rank.
    // five groups from "skip": label, n, extra (open issues, or tests with a failure), and "matches": how many groups there are
    public Task<IReadOnlyList<Row>> SplitAsync(Caller who, string project, string about, string by, string type, string state, int level, int month, Period? when,
        int skip, CancellationToken ct, string kind = "")
    {
        var date = about == "assets" ? "a.CreatedDate" : "e.datCreated";
        var byMonth = $"COALESCE(DATENAME(month, {date}) + ' ' + CAST(YEAR({date}) AS varchar(4)), 'no date')";
        var piece = EquipmentName + " + COALESCE(', ' + NULLIF(e.sTag, ''), '')";
        var (label, from, where, extra) = (about, by) switch
        {
            ("equipment", _) => (by switch
                {
                    "project" => "p.sProjectID", "category" => "COALESCE(c.sCategory, 'no category')",
                    "level" => "COALESCE(l.sLevel, 'no level yet')", _ => byMonth,
                }, Pieces, PieceFilters + HavingAssets(state), "0"),
            ("assets", _) => (by switch { "project" => "p.sProjectID", "category" => "COALESCE(c.Category, 'no category')", _ => byMonth }, AssetRows, AssetFilters, "0"),
            ("tests", "failed") => (piece,
                "dbo.tblTestDataItem i JOIN dbo.tblTestData d ON d.lTestDataID = i.lTestDataID " +
                "JOIN dbo.tblProjectEquipment e ON e.lProjectEquipmentID = d.lPEquipmentID JOIN dbo.tblProjects p ON p.lProjectID = e.lProjectID",
                " AND i.bFailed = 1", "COUNT(DISTINCT d.lTestDataID)"),
            ("tests", _) => (by == "project" ? "p.sProjectID" : "t.kind + ' tests'",
                Tests + " t JOIN dbo.tblProjects p ON p.lProjectID = t.lProjectID",
                " AND (@state <> 'signed' OR t.dSigned IS NOT NULL) AND (@kind = '' OR t.kind = @kind)", "COUNT(t.dSigned)"),
            ("issues", "equipment") => (piece,
                "dbo.tblDeficiency i JOIN dbo.tblProjects p ON p.lProjectID = i.lProjectID " +
                "JOIN dbo.tblProjectEquipment e ON e.lProjectEquipmentID = i.EquipID AND e.lProjectID = i.lProjectID " +
                "LEFT JOIN dbo.tblDeficiencyStatus s ON s.DeficiencyStatusID = i.DeficiencyStatusID",
                IssueDates, "SUM(CASE WHEN s.Description = 'Open' THEN 1 ELSE 0 END)"),
            _ => ("p.sProjectID", IssueRows,
                " AND (@state = '' OR s.Description = CASE @state WHEN 'open' THEN 'Open' WHEN 'closed' THEN 'Closed' ELSE 'Pending Verification' END)" + IssueDates, "0"),
        };
        // two pieces with the same name stay two lines
        var group = by is "equipment" or "failed" ? "e.lProjectEquipmentID, e.sName, e.sTag" : label;
        var order = by == "month" ? $"MIN({date})" : "label";
        return Scoped(who, int.Parse(project),
            $"SELECT {label} AS label, COUNT(*) AS n, {extra} AS extra, COUNT(*) OVER () AS matches FROM {from} WHERE {Mine}{where} " +
            $"GROUP BY {group} ORDER BY {order} OFFSET CAST(@skip AS int) ROWS FETCH NEXT 5 ROWS ONLY{(about == "equipment" ? InOrder(state) : "")}",
            Dated(when, new() { ["type"] = type, ["state"] = state, ["level"] = level.ToString(), ["month"] = month.ToString(), ["skip"] = skip.ToString(), ["kind"] = kind }), ct);
    }

    // the first day of a period and the day after its last; empty = no limit
    private static Dictionary<string, string?> Dated(Period? when, Dictionary<string, string?> values)
    {
        values["from"] = when?.From.ToString("yyyyMMdd") ?? "";
        values["to"] = when?.To.ToString("yyyyMMdd") ?? "";
        if (values.TryGetValue("type", out var type))
        {
            var words = Words(type ?? "");
            for (var i = 0; i < 4; i++)
                values[$"w{i + 1}"] = i < words.Count ? words[i] : "";
        }
        return values;
    }

    // "Vertiv cooling units": each word, without a plural s, so they can be found in any order. One word needs no splitting.
    public static IReadOnlyList<string> Words(string type)
    {
        var words = type.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length < 2 ? []
            : words.Select(w => Regex.Replace(Regex.Replace(w, @"ies$", "", RegexOptions.IgnoreCase), @"(?<=\w{2}[^s])s$", "", RegexOptions.IgnoreCase))
                .Where(w => w.Length > 0).Take(4).ToList();
    }

    // every one of those words is somewhere in the text
    private static string EveryWord(string text) =>
        $" OR (@w1 <> '' AND {text} LIKE '%' + @w1 + '%' AND {text} LIKE '%' + @w2 + '%' AND {text} LIKE '%' + @w3 + '%' AND {text} LIKE '%' + @w4 + '%')";

    private const string Pieces =
        "dbo.tblProjectEquipment e JOIN dbo.tblProjects p ON p.lProjectID = e.lProjectID " +
        "LEFT JOIN dbo.tblClientEquipmentCategories c ON c.lCEquipmentCategoryID = e.lPECategoryID " +
        "LEFT JOIN dbo.tblProjectLevels l ON l.lPLevelID = e.CurrentLevel";

    // added only when asked for: the list of pieces that have an asset is read once (asking piece by piece takes half a minute)
    private static string HavingAssets(string state) => state is "with_assets" or "without_assets"
        ? $" AND e.lProjectEquipmentID {(state == "without_assets" ? "NOT " : "")}IN " +
          "(SELECT x.lProjectEquipmentID FROM dbo.Assets x WHERE x.IsActive = 1 AND x.lProjectEquipmentID IS NOT NULL)"
        : "";

    // left to itself SQL Server checks the assets again for every piece (10 seconds); in the order written it takes milliseconds
    private static string InOrder(string state) => state is "with_assets" or "without_assets" ? " OPTION (FORCE ORDER)" : "";

    private static readonly string PieceFilters =
        " AND (@type = '' OR c.sCategory LIKE '%' + @type + '%' OR e.sName LIKE '%' + @type + '%' OR e.sModel LIKE '%' + @type + '%'" +
        EveryWord("CONCAT(c.sCategory, ' ', e.sName, ' ', e.sModel, ' ', e.sTag)") + ") " +
        "AND (@state = '' OR (@state = 'started' AND l.lPLevelID IS NOT NULL) OR (@state = 'no_level' AND l.lPLevelID IS NULL) " +
        "OR @state IN ('with_assets', 'without_assets')) " +
        "AND (@level = 0 OR l.sLevel = 'Level ' + CAST(@level AS varchar(3))) AND (@month = 0 OR MONTH(e.datCreated) = @month) " +
        "AND (@from = '' OR e.datCreated >= CONVERT(datetime, NULLIF(@from, ''), 112)) AND (@to = '' OR e.datCreated < CONVERT(datetime, NULLIF(@to, ''), 112))";

    private const string AssetRows =
        "dbo.Assets a JOIN dbo.tblProjects p ON p.lProjectID = a.ProjectID LEFT JOIN dbo.AssetCategory c ON c.AssetCategoryID = a.AssetCategoryID";

    private static readonly string AssetFilters =
        " AND a.IsActive = 1 AND (@type = '' OR c.Category LIKE '%' + @type + '%' OR a.Description LIKE '%' + @type + '%'" +
        EveryWord("CONCAT(c.Category, ' ', a.Description)") + ") " +
        "AND (@month = 0 OR MONTH(a.CreatedDate) = @month) " +
        "AND (@from = '' OR a.CreatedDate >= CONVERT(datetime, NULLIF(@from, ''), 112)) AND (@to = '' OR a.CreatedDate < CONVERT(datetime, NULLIF(@to, ''), 112))";

    private Task<IReadOnlyList<Row>> Scoped(Caller who, int project, string sql, Dictionary<string, string?> values, CancellationToken ct,
        [CallerMemberName] string read = "")
    {
        values["admin"] = who.IsAdmin;
        values["group"] = who.GroupId;
        values["project"] = project.ToString();
        return Run("Projects", sql, values, ct, read);
    }

    // a lookup that fails is tried again; only after the last try does the caller hear about it
    private async Task<IReadOnlyList<Row>> Run(string connection, string sql, Dictionary<string, string?> values, CancellationToken ct,
        [CallerMemberName] string read = "")
    {
        var timer = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            string? error;
            try
            {
                var result = await db.QueryAsync(new DataQuery($"key1 {read}", connection, sql, MaxRows: 50, TimeoutSeconds: 10), values, tag, ct);
                if (result.Ok)
                {
                    Reads.Add($"{read}: {result.Rows.Count} rows, {timer.ElapsedMilliseconds} ms, try {attempt}");
                    return result.Rows.Select(Spoken).ToList();
                }
                error = result.Error;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                error = ex.Message;
            }
            if (attempt >= Tries)
            {
                Reads.Add($"{read}: FAILED after {attempt} tries, {error}");
                throw new LookupFailedException($"Key 1 lookup {read} failed: {error}");
            }
            await Task.Delay(RetryAfter, ct);
        }
    }

    // a row as it is to be said: projects by their short names, and names written in capitals in normal case
    private Row Spoken(Row row)
    {
        var said = new Dictionary<string, string?>(row, StringComparer.OrdinalIgnoreCase);
        foreach (var column in (string[])["project", "label"])
            if (said.GetValueOrDefault(column) is { } full && _short.TryGetValue(full, out var brief))
                said[column] = brief;
        foreach (var column in (string[])["name", "equipment"])
            if (said.GetValueOrDefault(column) is { Length: > 0 } name)
                said[column] = SpokenNames.NormalCase(name);
        return said;
    }

    private static int N(Row row, string column) => int.TryParse(row[column], out var n) ? n : 0;

    // name, group and role of a user, read out of the ASP.NET profile text (the same statement the current flow uses)
    private const string Recognise =
        """
        SELECT TOP (1) LTRIM(RTRIM(f.val)) AS first_name, LTRIM(RTRIM(l.val)) AS last_name, ISNULL(CAST(SUBSTRING(g.val, CHARINDEX('<int>', g.val) + 5, CHARINDEX('</int>', g.val) - CHARINDEX('<int>', g.val) - 5) AS int), 0) AS user_group_id, CASE WHEN EXISTS (SELECT 1 FROM dbo.aspnet_UsersInRoles ur JOIN dbo.aspnet_Roles r ON r.RoleId = ur.RoleId WHERE ur.UserId = u.UserId AND r.RoleName = 'Administrator') THEN 1 ELSE 0 END AS is_admin FROM dbo.aspnet_Users u LEFT JOIN dbo.aspnet_Profile pr ON pr.UserId = u.UserId OUTER APPLY (SELECT CAST(pr.PropertyNames AS nvarchar(max)) AS n, CAST(pr.PropertyValuesString AS nvarchar(max)) AS v) x OUTER APPLY (SELECT SUBSTRING(x.n, NULLIF(CHARINDEX('FirstName:S:', x.n), 0) + 12, 30) AS a) fa OUTER APPLY (SELECT CAST(LEFT(fa.a, CHARINDEX(':', fa.a) - 1) AS int) AS s, SUBSTRING(fa.a, CHARINDEX(':', fa.a) + 1, 30) AS b) fb OUTER APPLY (SELECT CASE WHEN CAST(LEFT(fb.b, CHARINDEX(':', fb.b) - 1) AS int) > 0 THEN SUBSTRING(x.v, fb.s + 1, CAST(LEFT(fb.b, CHARINDEX(':', fb.b) - 1) AS int)) END AS val) f OUTER APPLY (SELECT SUBSTRING(x.n, NULLIF(CHARINDEX('LastName:S:', x.n), 0) + 11, 30) AS a) la OUTER APPLY (SELECT CAST(LEFT(la.a, CHARINDEX(':', la.a) - 1) AS int) AS s, SUBSTRING(la.a, CHARINDEX(':', la.a) + 1, 30) AS b) lb OUTER APPLY (SELECT CASE WHEN CAST(LEFT(lb.b, CHARINDEX(':', lb.b) - 1) AS int) > 0 THEN SUBSTRING(x.v, lb.s + 1, CAST(LEFT(lb.b, CHARINDEX(':', lb.b) - 1) AS int)) END AS val) l OUTER APPLY (SELECT SUBSTRING(x.n, NULLIF(CHARINDEX('UserGroupID:S:', x.n), 0) + 14, 30) AS a) ga OUTER APPLY (SELECT CAST(LEFT(ga.a, CHARINDEX(':', ga.a) - 1) AS int) AS s, SUBSTRING(ga.a, CHARINDEX(':', ga.a) + 1, 30) AS b) gb OUTER APPLY (SELECT CASE WHEN CAST(LEFT(gb.b, CHARINDEX(':', gb.b) - 1) AS int) > 0 THEN SUBSTRING(x.v, gb.s + 1, CAST(LEFT(gb.b, CHARINDEX(':', gb.b) - 1) AS int)) END AS val) g WHERE u.UserId = @id
        """;
}
