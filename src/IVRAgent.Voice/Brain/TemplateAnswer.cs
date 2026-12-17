using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVRAgent.Application.Abstractions;
using IVRAgent.Voice.Flows;

namespace IVRAgent.Voice.Brain;

// What the model gets from a template (a query of a lean flow, BrainTools.RunTemplateAsync). Everything the answer needs that is arithmetic is done HERE or in the
// template's own SQL, never by the model: how many there are in all, the ratios the flow names, the difference of two things compared. Seen in the question bank of
// 26 Nov: the model worked out "2,090 more" itself (right, but no result held that figure, and the figure check blocked it). Nothing is ever summed over the rows shown:
// they may be only the first of many.
//   { "ok": true, "rows": [ { ..., "pct_started": "34.4" } ], "total_rows": "120", "showing": "...", "differences": { ... }, "not_theirs": [ ... ], "their_choices": [ ... ] }
public static partial class TemplateAnswer
{
    public static string Json(FlowQuery query, IReadOnlyDictionary<string, string?> values, QueryResult result, IReadOnlyList<string> notTheirs, IReadOnlyList<string> choices, IReadOnlyDictionary<string, string>? asked = null,
        IReadOnlyList<IReadOnlyDictionary<string, string?>>? split = null, IReadOnlyDictionary<string, object>? takenAs = null, IReadOnlyList<IReadOnlyDictionary<string, string?>>? also = null,
        IReadOnlyList<string>? closest = null)
    {
        var totalColumn = query.Total;
        var rows = result.Rows.Select(r => Row(r, query, totalColumn)).ToList();
        var total = totalColumn is not null && result.Rows.Count > 0 && result.Rows[0].TryGetValue(totalColumn, out var t) && !string.IsNullOrWhiteSpace(t)
            ? t : result.Rows.Count.ToString(CultureInfo.InvariantCulture);

        // what these rows are ABOUT, first: what was asked for, and, for an argument that names one of their own things and was not given, that it is all of theirs. Without it
        // "0 rows" says nothing of what there are none of (seen in the bank: no battery system is unstarted, told as "none have started"), and one project's figures look like the whole's.
        var about = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in query.Args.Where(a => !a.Name.Equals("top", StringComparison.OrdinalIgnoreCase)))
            if (asked?.FirstOrDefault(x => x.Key.Equals(arg.Name, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } given)
                about[arg.Name] = given;
        if (query.Named.Keys.FirstOrDefault() is { } ownThing && !query.Named.Keys.Any(about.ContainsKey))
            about[ownThing] = Policy.Policy.Current.Text("templateAllTheirs");

        // the figures of all the rows, once, off the rows
        var whole = rows.Count == 0 ? [] : query.Whole.Where(rows[0].ContainsKey).ToDictionary(c => c, c => rows[0][c], StringComparer.OrdinalIgnoreCase);
        foreach (var column in whole.Keys)
            rows.ForEach(r => r.Remove(column));

        // only examples: different ones (the first column is what each is called), and never more than may be named
        if (query.Show > 0 && rows.Count > query.Show)
            rows = rows.DistinctBy(r => r.Values.FirstOrDefault()).Take(query.Show).ToList();

        var answer = new Dictionary<string, object?> { ["ok"] = true, ["looked_for"] = about, ["rows"] = rows, ["total_rows"] = total };
        if (whole.Count > 0)
            answer["whole"] = whole;
        if (split is { Count: > 0 })
            answer["split"] = split.Select(r => r.ToDictionary(c => c.Key, c => Spoken(c.Value))).ToList();   // where ALL the matches are (it adds up to total_rows)
        if (decimal.TryParse(total, NumberStyles.Number, CultureInfo.InvariantCulture, out var all) && all > rows.Count)
            answer["showing"] = Policy.Policy.Current.Text("templateShowing", ("shown", rows.Count.ToString(CultureInfo.InvariantCulture)), ("total", total));

        // two things compared: the difference of each figure, the first named minus the second
        if (query.Compare is { Args.Count: 2 } compare && rows.Count == 2)
        {
            var first = values.GetValueOrDefault(compare.Args[0])?.Trim() ?? "";
            var a = first.Length == 0 ? 0 : Math.Max(0, rows.FindIndex(r => (r.GetValueOrDefault(compare.Column) ?? "").Contains(first, StringComparison.OrdinalIgnoreCase)));
            var (one, two) = (rows[a], rows[1 - a]);
            var differences = new Dictionary<string, string?>();
            foreach (var (column, value) in one)
                if (column != compare.Column && Decimal(value) is { } x && Decimal(two.GetValueOrDefault(column)) is { } y)
                    differences[column] = Number(x - y);
            answer["differences"] = new Dictionary<string, object?>
            {
                ["of"] = one.GetValueOrDefault(compare.Column), ["minus"] = two.GetValueOrDefault(compare.Column), ["by"] = differences,
            };
        }

        // the things of a side-by-side template TOGETHER (two projects, all of them): only when every row is here, so the sums are of the whole, and only of the columns the
        // flow says may be added up
        if (query.Compare is { Sum.Count: > 0 } sums && rows.Count > 1 && total == rows.Count.ToString(CultureInfo.InvariantCulture))
        {
            var together = new Dictionary<string, string?>();
            foreach (var column in sums.Sum.Where(c => rows.All(r => Decimal(r.GetValueOrDefault(c)) is not null)))
                together[column] = Number(rows.Sum(r => Decimal(r.GetValueOrDefault(column))!.Value));
            foreach (var (name, ratio) in query.Ratios)
                if (Decimal(together.GetValueOrDefault(ratio.Part)) is { } part && Decimal(together.GetValueOrDefault(ratio.Of)) is { } of)
                    together[name] = Ratio(part, of, ratio.Percent);
            answer["together"] = together;
        }

        var notes = new List<string>();
        if (takenAs is { Count: > 0 })
        {
            answer["taken_as"] = takenAs;
            notes.Add(Policy.Policy.Current.Text("templateTakenAs"));
        }
        if (also is { Count: > 0 })
        {
            answer["also"] = also.Select(r => r.ToDictionary(c => c.Key, c => Spoken(c.Value))).ToList();
            notes.Add(Policy.Policy.Current.Text("templateAlso"));
        }
        if (notes.Count > 0)
            answer["instruction"] = string.Join(" ", notes);

        if (closest is { Count: > 0 } && rows.Count == 0)
        {
            answer["closest_names"] = closest;
            answer["instruction"] = Policy.Policy.Current.Text("templateClosest");
        }
        else if (notTheirs.Count > 0)
        {
            answer["not_theirs"] = notTheirs;
            answer["their_choices"] = choices;
            answer["instruction"] = Policy.Policy.Current.Text("templateNothingTheirs");
        }
        else if (rows.Count == 0)
            answer["instruction"] = Policy.Policy.Current.Text("templateNothing");
        return JsonSerializer.Serialize(answer);
    }

    private static Dictionary<string, string?> Row(IReadOnlyDictionary<string, string?> row, FlowQuery query, string? totalColumn)
    {
        var spoken = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, value) in row)
            if (column != totalColumn)
                spoken[column] = Spoken(value);
        foreach (var (name, ratio) in query.Ratios)
            spoken[name] = Ratio(Decimal(row.GetValueOrDefault(ratio.Part)), Decimal(row.GetValueOrDefault(ratio.Of)), ratio.Percent);
        return spoken;
    }

    private static string? Ratio(decimal? part, decimal? of, bool percent) =>
        part is { } p && of is { } o && o != 0 ? Number(percent ? Math.Round(100m * p / o, 1, MidpointRounding.AwayFromZero) : Math.Round(p / o, 2, MidpointRounding.AwayFromZero)) : null;

    private static decimal? Decimal(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static readonly string[] Months = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames[..12];

    [GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})(?:[ T]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?)?$")]
    private static partial Regex DateText();

    [GeneratedRegex(@"^(\d{4})-(\d{2})$")]
    private static partial Regex MonthText();

    [GeneratedRegex(@"^-?\d+\.\d{3,}$")]
    private static partial Regex LongDecimal();

    // A value as it is said: dates and months in words ("October 21, 2026", "November 2026"), a long decimal rounded (2 places under 100, else 1)
    public static string? Spoken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;
        if (DateText().Match(value) is { Success: true } date && int.TryParse(date.Groups[2].Value, out var month) && month is >= 1 and <= 12)
            return $"{Months[month - 1]} {int.Parse(date.Groups[3].Value, CultureInfo.InvariantCulture)}, {date.Groups[1].Value}";
        if (MonthText().Match(value) is { Success: true } ym && int.TryParse(ym.Groups[2].Value, out var m) && m is >= 1 and <= 12)
            return $"{Months[m - 1]} {ym.Groups[1].Value}";
        if (LongDecimal().IsMatch(value) && Decimal(value) is { } d)
            return Number(Math.Round(d, Math.Abs(d) < 100 ? 2 : 1, MidpointRounding.AwayFromZero));
        return value;
    }
}
