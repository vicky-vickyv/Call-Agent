using System.Text.Json;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Voice.Issues;

// one question of a project issue: whose list the caller picks from, and the column the pick goes to
public sealed record IssueStep(string Column, string Ask, string ReadBack, string None, string List);

// how an issue is created in the client's database (see Data/issues.json)
public sealed record ProjectIssue(string Connection, string Table, string Words, string Topics, string Allowed, IReadOnlyList<IssueStep> Steps,
    IReadOnlyDictionary<string, string> Columns, IReadOnlyDictionary<string, int> Fixed, string Find);

public sealed record IssueRealm(string Name, string Flow, string App, string KnownBy, string Said, string Reporter, ProjectIssue? Project, string Prefix = "");

// What can be reported, as written in Data/issues.json. No file, or a file that cannot be used, means the tool is not offered.
public sealed class IssueCatalog
{
    public IReadOnlyList<IssueRealm> Realms { get; private init; } = [];
    // words a caller says when describing a problem, which the speech recogniser is told to listen for on the app support key
    public IReadOnlyList<string> Keyterms { get; private init; } = [];
    public IssueRealm? Realm(string name) => Realms.FirstOrDefault(r => r.Name == name);
    public IssueRealm? OfFlow(string flow) => Realms.FirstOrDefault(r => r.Flow == flow);

    public static readonly IssueCatalog Empty = new();

    private sealed record StepFile(string Column, string Ask, string ReadBack, string None, JsonElement List);
    private sealed record ProjectFile(string Connection, string Table, string Words, string Topics, JsonElement Allowed, List<StepFile> Steps,
        Dictionary<string, string> Columns, Dictionary<string, int>? Fixed, JsonElement Find);
    private sealed record RealmFile(string Flow, string App, string KnownBy, string Said, JsonElement Reporter, ProjectFile? Project, string? Prefix);
    private sealed record Definitions(Dictionary<string, RealmFile> Realms, List<string>? Keyterms);

    // throws InvalidOperationException, saying what is wrong
    public static IssueCatalog Load(string file)
    {
        var read = JsonSerializer.Deserialize<Definitions>(File.ReadAllText(file),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
            ?? throw new InvalidOperationException("the file is empty");

        static string Sql(JsonElement e)
        {
            var sql = e.ValueKind == JsonValueKind.Array ? string.Join(" ", e.EnumerateArray().Select(line => line.GetString())) : e.GetString() ?? "";
            var problems = SqlGuard.CheckSelect(sql);
            return problems.Count == 0 ? sql : throw new InvalidOperationException($"a query is not allowed: {problems[0]}");
        }

        ProjectIssue? Project(ProjectFile? p)
        {
            if (p is null)
                return null;
            var names = p.Columns.Values.Concat((p.Fixed ?? []).Keys).Concat(p.Steps.Select(s => s.Column)).ToList();
            if (!SqlGuard.IsTableName(p.Table) || !names.All(SqlGuard.IsIdentifier) || !new[] { "project", "description", "user" }.All(p.Columns.ContainsKey))
                throw new InvalidOperationException("the table or a column of a new issue is not right");
            return new ProjectIssue(p.Connection, p.Table, p.Words, p.Topics, Sql(p.Allowed),
                p.Steps.Select(s => new IssueStep(s.Column, s.Ask, s.ReadBack, s.None, Sql(s.List))).ToList(), p.Columns, p.Fixed ?? [], Sql(p.Find));
        }

        return new IssueCatalog { Keyterms = (read.Keyterms ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList(), Realms = read.Realms.Select(r => new IssueRealm(r.Key, r.Value.Flow, r.Value.App, r.Value.KnownBy, r.Value.Said, Sql(r.Value.Reporter), Project(r.Value.Project), r.Value.Prefix?.Trim() ?? "")).ToList() };
    }
}
