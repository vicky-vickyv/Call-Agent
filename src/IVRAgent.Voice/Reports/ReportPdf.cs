using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace IVRAgent.Voice.Reports;

public sealed record ReportTable(string Heading, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows, bool Cut);

// A report as a landscape A4 PDF: a title, who it is for, and one table for each section
public static class ReportPdf
{
    private const double PageWidthCm = 26.7;

    static ReportPdf()
    {
        if (OperatingSystem.IsWindows())
            GlobalFontSettings.UseWindowsFontsUnderWindows = true;
    }

    public static byte[] Build(string title, string preparedFor, DateTime at, IReadOnlyList<ReportTable> tables)
    {
        var document = new Document();
        var style = document.Styles[StyleNames.Normal]!;
        style.Font.Name = "Arial";
        style.Font.Size = 8.5;

        var page = document.AddSection();
        page.PageSetup = document.DefaultPageSetup.Clone();
        // landscape, given as sizes: the copied default already holds A4's portrait width and height
        page.PageSetup.PageWidth = Unit.FromCentimeter(29.7);
        page.PageSetup.PageHeight = Unit.FromCentimeter(21);
        page.PageSetup.LeftMargin = page.PageSetup.RightMargin = page.PageSetup.TopMargin = page.PageSetup.BottomMargin = Unit.FromCentimeter(1.5);
        var number = page.Footers.Primary.AddParagraph();
        number.Format.Alignment = ParagraphAlignment.Right;
        number.AddText("Page ");
        number.AddPageField();

        var head = page.AddParagraph(title);
        head.Format.Font.Size = 16;
        head.Format.Font.Bold = true;
        page.AddParagraph($"Prepared for {preparedFor} on {at:MMMM d, yyyy 'at' HH:mm}").Format.SpaceAfter = 8;

        foreach (var data in tables)
        {
            var heading = page.AddParagraph(data.Heading);
            heading.Format.Font.Size = 11;
            heading.Format.Font.Bold = true;
            heading.Format.SpaceBefore = 10;
            heading.Format.SpaceAfter = 4;
            heading.Format.KeepWithNext = true;
            if (data.Rows.Count == 0)
            {
                page.AddParagraph("Nothing to show.");
                continue;
            }

            var table = page.AddTable();
            table.Borders.Width = 0.4;
            table.Borders.Color = Colors.LightGray;
            // wider columns for longer text, none so wide that the others are squeezed out
            var weights = data.Columns.Select(c => Math.Clamp(data.Rows.Take(200).Select(r => r.GetValueOrDefault(c)?.Length ?? 0).Append(c.Length).Max(), 6, 45)).ToList();
            foreach (var weight in weights)
                table.AddColumn(Unit.FromCentimeter(PageWidthCm * weight / weights.Sum()));
            var top = table.AddRow();
            top.HeadingFormat = true;
            top.Format.Font.Bold = true;
            top.Shading.Color = Colors.WhiteSmoke;
            for (var i = 0; i < data.Columns.Count; i++)
                top.Cells[i].AddParagraph(data.Columns[i]);
            foreach (var row in data.Rows)
            {
                var line = table.AddRow();
                for (var i = 0; i < data.Columns.Count; i++)
                    line.Cells[i].AddParagraph(row.GetValueOrDefault(data.Columns[i]) ?? "");
            }
            if (data.Cut)
                page.AddParagraph($"Only the first {data.Rows.Count} lines are shown.");
        }

        var renderer = new PdfDocumentRenderer { Document = document };
        renderer.RenderDocument();
        using var file = new MemoryStream();
        renderer.PdfDocument.Save(file, false);
        return file.ToArray();
    }
}
