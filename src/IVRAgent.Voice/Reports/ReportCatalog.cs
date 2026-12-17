using System.Text.Json;
using IVRAgent.Application.Abstractions;

namespace IVRAgent.Voice.Reports;

public sealed record ReportSection(string Heading, string Sql);

// One fixed report. The caller only names it: what is in it cannot be filtered or changed. Asked: words that pick it.
public sealed record Report(string Key, string Realm, string Spoken, string Title, string Asked, IReadOnlyList<ReportSection> Sections);

// Flow: the flow that offers the realm's reports. Email: reads the caller's address. User: reads an active user's first name; null = the flow's own user rule.
public sealed record ReportRealm(string Name, string Flow, string Email, string? User);

// The fixed reports, as written in Data/reports.json: which databases, who may see what, and the queries. No file, or a file that
// cannot be used, means no report is offered.
public sealed class ReportCatalog
{
    public IReadOnlyList<ReportRealm> Realms { get; private init; } = [];
    public IReadOnlyList<Report> All { get; private init; } = [];

    public IReadOnlyList<Report> For(string realm) => All.Where(r => r.Realm == realm).ToList();
    public ReportRealm? Realm(string name) => Realms.FirstOrDefault(r => r.Name == name);
    public ReportRealm? OfFlow(string flow) => Realms.FirstOrDefault(r => r.Flow == flow);

    public static readonly ReportCatalog Empty = new();

    private sealed record RealmFile(string Flow, JsonElement Email, JsonElement? User);
    private sealed record SectionFile(string Heading, JsonElement Sql);
    private sealed record ReportDefinition(string Key, string Realm, string Spoken, string Title, string Asked, List<SectionFile> Sections);
    private sealed record Definitions(Dictionary<string, RealmFile> Realms, Dictionary<string, JsonElement>? Parts, List<ReportDefinition> Reports);

    // throws InvalidOperationException, saying what is wrong
    public static ReportCatalog Load(string file)
    {
        var read = JsonSerializer.Deserialize<Definitions>(File.ReadAllText(file),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
            ?? throw new InvalidOperationException("the file is empty");

        // a query, or a part, may be written as a list of lines
        static string Text(JsonElement e) =>
            e.ValueKind == JsonValueKind.Array ? string.Join(" ", e.EnumerateArray().Select(line => line.GetString())) : e.GetString() ?? "";
        var parts = (read.Parts ?? []).ToDictionary(p => p.Key, p => Text(p.Value));
        string Sql(JsonElement e)
        {
            var sql = parts.Aggregate(Text(e), (text, part) => text.Replace("{" + part.Key + "}", part.Value));
            var problems = SqlGuard.CheckSelect(sql);
            return problems.Count == 0 ? sql : throw new InvalidOperationException($"a query is not allowed: {problems[0]}");
        }

        var realms = read.Realms.Select(r => new ReportRealm(r.Key, r.Value.Flow, Sql(r.Value.Email), r.Value.User is { } user ? Sql(user) : null)).ToList();
        var reports = read.Reports.Select(r => new Report(r.Key, r.Realm, r.Spoken, r.Title, r.Asked,
            r.Sections.Select(s => new ReportSection(s.Heading, Sql(s.Sql))).ToList())).ToList();
        if (reports.FirstOrDefault(r => realms.All(x => x.Name != r.Realm)) is { } lost)
            throw new InvalidOperationException($"the report {lost.Key} names a realm that is not there");
        return new ReportCatalog { Realms = realms, All = reports };
    }
}
