using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using LawHive.Contracts;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Text;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LawHive.Extraction.Api.Extractors;

/// <summary>Word documents: paragraphs and tables in reading order, split into pages on explicit/rendered page breaks.</summary>
public sealed class DocxExtractor : IDocumentExtractor
{
    public IReadOnlySet<FileFormat> Formats { get; } = new HashSet<FileFormat> { FileFormat.Docx };

    public Task<ExtractorOutput> ExtractAsync(ExtractionInput input, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(input.Bytes, writable: false);
        using var doc = WordprocessingDocument.Open(stream, false);
        var body = doc.MainDocumentPart?.Document?.Body;

        var pages = new List<StringBuilder> { new() };
        if (body is not null)
        {
            foreach (var element in body.ChildElements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (element)
                {
                    case W.Paragraph p:
                        AppendParagraph(p, pages);
                        break;
                    case W.Table t:
                        AppendTable(t, pages[^1]);
                        break;
                }
            }
        }

        var result = pages
            .Select(sb => TextNormalizer.Normalize(sb.ToString()))
            .Where(t => t.Length > 0)
            .Select((text, i) => new ExtractedPage(i + 1, text, 1.0, ExtractionEngine.Native, []))
            .ToList();
        if (result.Count == 0) result.Add(new ExtractedPage(1, "", 0, ExtractionEngine.Native, ["Document contains no text"]));
        return Task.FromResult(new ExtractorOutput(result));
    }

    private static void AppendParagraph(W.Paragraph paragraph, List<StringBuilder> pages)
    {
        foreach (var node in paragraph.Descendants())
        {
            switch (node)
            {
                case W.Text text:
                    pages[^1].Append(text.Text);
                    break;
                case W.TabChar:
                    pages[^1].Append('\t');
                    break;
                case W.Break br when br.Type?.Value == W.BreakValues.Page:
                case W.LastRenderedPageBreak:
                    if (pages[^1].Length > 0) pages.Add(new StringBuilder());
                    break;
                case W.Break:
                    pages[^1].Append('\n');
                    break;
            }
        }
        pages[^1].Append('\n');
    }

    private static void AppendTable(W.Table table, StringBuilder sb)
    {
        foreach (var row in table.Elements<W.TableRow>())
        {
            var cells = row.Elements<W.TableCell>()
                .Select(c => string.Join(' ', c.Descendants<W.Text>().Select(t => t.Text)).Trim());
            sb.Append(string.Join(" | ", cells)).Append('\n');
        }
        sb.Append('\n');
    }
}
