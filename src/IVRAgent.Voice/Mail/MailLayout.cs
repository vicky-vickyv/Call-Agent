using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace IVRAgent.Voice.Mail;

// one line of details; Tone ("high", "medium", "low") shows the value as a coloured badge
public sealed record NoticeRow(string Label, string Value, string? Tone = null);

// what one mail says, whatever it looks like. Tone colours the bar beside the title
public sealed record Notice(string Title, string Sub, string Tone, IReadOnlyList<string> Intro, IReadOnlyList<NoticeRow> Rows, string? Quote, string? Note, string Reason);

public sealed record WrittenMail(string Text, string? Html, byte[]? Logo);

// The one layout of the agent's mails (Data/mail/notice.html and logo.png). Every mail has a plain-text copy; without the two files that is all it has.
public sealed class MailLayout(string folder, Func<string> agent)
{
    private static readonly Dictionary<string, (string Colour, string Soft)> Tones = new()
    {
        ["brand"] = ("#3e5bef", "#edf0fe"), ["high"] = ("#b42318", "#fdecec"), ["medium"] = ("#b9831e", "#fbf3e3"), ["low"] = ("#2e9c74", "#e9f5f0"),
    };

    public WrittenMail Write(Notice notice)
    {
        var text = Plain(notice);
        var page = Path.Combine(folder, "notice.html");
        var logo = Path.Combine(folder, "logo.png");
        return File.Exists(page) && File.Exists(logo) ? new(text, Html(File.ReadAllText(page), notice), File.ReadAllBytes(logo)) : new(text, null, null);
    }

    private static string Plain(Notice n)
    {
        var text = new StringBuilder();
        foreach (var line in n.Intro)
            text.Append(line).Append("\r\n");
        if (n.Rows.Count > 0)
            text.Append("\r\n");
        foreach (var row in n.Rows)
            text.Append(row.Label).Append(": ").Append(row.Value).Append("\r\n");
        if (n.Quote is not null)
            text.Append("\r\nWhat we heard:\r\n").Append(n.Quote).Append("\r\n");
        if (n.Note is not null)
            text.Append("\r\n").Append(n.Note).Append("\r\n");
        return text.ToString();
    }

    private string Html(string page, Notice n)
    {
        string Block(string name)
        {
            var found = Regex.Match(page, $"<!--{name}-->(?<inner>.*?)<!--/{name}-->", RegexOptions.Singleline);
            var inner = found.Groups["inner"].Value;
            if (found.Success)
                page = page.Remove(found.Index, found.Length);
            return inner;
        }
        var (row, badge, quote, note) = (Block("row"), Block("badge"), Block("quote"), Block("note"));
        // the file's own comment is not for the reader
        page = Regex.Replace(page, "<!--.*?-->\r?\n?", "", RegexOptions.Singleline);

        static string Safe(string value) => WebUtility.HtmlEncode(value);
        // each place is filled once, so nothing a caller said is ever read as a place to fill
        static string Fill(string template, Func<string, string> value) => Regex.Replace(template, @"\{\{(\w+)\}\}", m => value(m.Groups[1].Value));
        var tone = Tones.GetValueOrDefault(n.Tone, Tones["brand"]);
        var rows = string.Concat(n.Rows.Select(r =>
        {
            var value = Safe(r.Value);
            if (r.Tone is { } t && Tones.TryGetValue(t, out var colours))
                value = Fill(badge, place => place switch { "soft" => colours.Soft, "colour" => colours.Colour, _ => value });
            return Fill(row, place => place == "label" ? Safe(r.Label) : value);
        }));
        var time = DateTime.UtcNow.ToString("d MMM yyyy '·' h:mm tt 'UTC'", CultureInfo.InvariantCulture);
        return Fill(page, place => place switch
        {
            "agent" => Safe(agent()),
            "time" => Safe(time),
            "accent" => tone.Colour,
            "title" => Safe(n.Title),
            "sub" => Safe(n.Sub),
            "intro" => string.Join("<br>", n.Intro.Select(Safe)),
            "rows" => rows,
            "quote" => n.Quote is null ? "" : Fill(quote, _ => Safe(n.Quote)),
            "note" => n.Note is null ? "" : Fill(note, _ => Safe(n.Note)),
            "reason" => Safe(n.Reason),
            _ => "",
        });
    }
}
