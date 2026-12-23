using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace LawHive.Documents.Api.Export;

/// <summary>Converts a Markdown draft into a Word document a lawyer can finish in Word.</summary>
public static partial class DocxExporter
{
    [GeneratedRegex(@"\s?\[(?:[SF]\d+)(?:\s*[,;]\s*[SF]?\d+)*\]")]
    private static partial Regex CitationTags();

    [GeneratedRegex(@"(\*\*[^*]+\*\*|\[\[MISSING:[^\]]+\]\])")]
    private static partial Regex InlineTokens();

    public static string StripCitations(string markdown) => CitationTags().Replace(markdown, "");

    public static byte[] Build(string title, string markdown, bool removeCitations)
    {
        var content = removeCitations ? StripCitations(markdown) : markdown;
        using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body());
            var body = main.Document.Body!;

            var lines = content.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd();
                if (line.TrimStart().StartsWith('|'))
                {
                    var tableLines = new List<string>();
                    while (i < lines.Length && lines[i].TrimStart().StartsWith('|')) tableLines.Add(lines[i++].Trim());
                    i--;
                    body.Append(BuildTable(tableLines));
                    continue;
                }

                if (line.StartsWith("### ")) body.Append(Heading(line[4..], 24));
                else if (line.StartsWith("## ")) body.Append(Heading(line[3..], 28));
                else if (line.StartsWith("# ")) body.Append(Heading(line[2..], 34));
                else if (line.TrimStart().StartsWith("- ") || line.TrimStart().StartsWith("* ")) body.Append(Paragraph("•  " + line.TrimStart()[2..], indentTwips: 360));
                else if (line.Trim() == "---") body.Append(new Paragraph());
                else body.Append(Paragraph(line));
            }

            body.Append(new SectionProperties(new PageMargin { Top = 1440, Bottom = 1440, Left = 1440, Right = 1440 }));
            doc.PackageProperties.Title = title;
            doc.PackageProperties.Creator = "LawHive";
            main.Document.Save();
        }
        return stream.ToArray();
    }

    private static Paragraph Heading(string text, int halfPoints) =>
        new(new ParagraphProperties(new SpacingBetweenLines { Before = "240", After = "120" }),
            new Run(new RunProperties(new Bold(), new FontSize { Val = halfPoints.ToString() }), new Text(text.Trim()) { Space = SpaceProcessingModeValues.Preserve }));

    private static Paragraph Paragraph(string text, int indentTwips = 0)
    {
        var paragraph = new Paragraph(new ParagraphProperties(
            new SpacingBetweenLines { After = "120" },
            new Indentation { Left = indentTwips.ToString() }));
        foreach (var token in InlineTokens().Split(text))
        {
            if (token.Length == 0) continue;
            var props = new RunProperties(new FontSize { Val = "22" });
            var value = token;
            if (token.StartsWith("**") && token.EndsWith("**") && token.Length > 4)
            {
                props.Append(new Bold());
                value = token[2..^2];
            }
            else if (token.StartsWith("[[MISSING:"))
            {
                props.Append(new Highlight { Val = HighlightColorValues.Yellow });
            }
            paragraph.Append(new Run(props, new Text(value) { Space = SpaceProcessingModeValues.Preserve }));
        }
        return paragraph;
    }

    private static Table BuildTable(List<string> lines)
    {
        var table = new Table(new TableProperties(
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4 }, new BottomBorder { Val = BorderValues.Single, Size = 4 },
                new LeftBorder { Val = BorderValues.Single, Size = 4 }, new RightBorder { Val = BorderValues.Single, Size = 4 },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 }, new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 }),
            new TableWidth { Type = TableWidthUnitValues.Pct, Width = "5000" }));
        var first = true;
        foreach (var line in lines)
        {
            var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToList();
            if (cells.All(c => c.Length > 0 && c.All(ch => ch is '-' or ':'))) continue; // separator row
            var row = new TableRow();
            foreach (var cell in cells)
            {
                var run = new Run(new Text(cell) { Space = SpaceProcessingModeValues.Preserve });
                if (first) run.PrependChild(new RunProperties(new Bold()));
                row.Append(new TableCell(new Paragraph(run)));
            }
            table.Append(row);
            first = false;
        }
        return table;
    }
}
