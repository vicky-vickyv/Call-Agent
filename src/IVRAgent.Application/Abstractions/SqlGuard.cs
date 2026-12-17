using System.Text.RegularExpressions;

namespace IVRAgent.Application.Abstractions;

// What a query or a table name in a flow must look like before it is ever run. The SQL is data
// written by a person, so it is checked when the file loads: ONE read-only SELECT, nothing that changes or leaves the database.
public static partial class SqlGuard
{
    [GeneratedRegex(@"\b(?:INSERT|UPDATE|DELETE|DROP|ALTER|CREATE|EXEC|EXECUTE|MERGE|TRUNCATE|GRANT|REVOKE|DENY|INTO|BACKUP|RESTORE|SHUTDOWN|OPENROWSET|OPENQUERY|OPENDATASOURCE|OPENXML|WAITFOR|DBCC|KILL|RECONFIGURE|USE|DECLARE|SET|BULK|XP_\w+|SP_\w+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();

    [GeneratedRegex(@"'(?:[^']|'')*'")]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"(?<![@\w])@([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex Parameter();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();

    // The @parameters of a statement, in order of first use, without duplicates (case-insensitive). String literals are not searched.
    public static List<string> Parameters(string sql)
    {
        var names = new List<string>();
        foreach (Match m in Parameter().Matches(StringLiteral().Replace(sql ?? "", "''")))
            if (!names.Contains(m.Groups[1].Value, StringComparer.OrdinalIgnoreCase))
                names.Add(m.Groups[1].Value);
        return names;
    }

    // Problems with a query (empty = it may be run)
    public static List<string> CheckSelect(string? sql)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(sql))
        {
            problems.Add("the sql is empty");
            return problems;
        }

        var text = sql.Trim();
        if (!text.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase))
            problems.Add("it must start with SELECT");

        var code = StringLiteral().Replace(text, "''");   // words inside quotes ('delete') are only text
        if (code.Contains("--") || code.Contains("/*"))
            problems.Add("it must not contain comments (-- or /* */)");
        if (code.Contains(';'))
            problems.Add("it must be ONE statement: no ;");
        if (code.Contains("@@"))
            problems.Add("it must not use system variables (@@)");
        if (Forbidden().Match(code) is { Success: true } bad)
            problems.Add($"it may only read: \"{bad.Value.ToUpperInvariant()}\" is not allowed");
        return problems;
    }

    public static bool IsIdentifier(string? name) => name is not null && Identifier().IsMatch(name);

    // A value matched with LIKE: its own % _ [ are only text
    public static string EscapeLike(string value) =>
        value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    // "dbo.AgentRequest" or "AgentRequest": one or two plain identifiers
    public static bool IsTableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var parts = name.Split('.');
        return parts.Length is 1 or 2 && parts.All(IsIdentifier);
    }

    // The table name quoted for SQL Server ([dbo].[AgentRequest]); only after IsTableName
    public static string QuoteTable(string table) => string.Join('.', table.Split('.').Select(p => $"[{p}]"));
}
