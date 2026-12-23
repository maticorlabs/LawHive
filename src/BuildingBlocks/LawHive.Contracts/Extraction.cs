using System.Text;
using System.Text.Json.Serialization;

namespace LawHive.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ExtractionEngine>))]
public enum ExtractionEngine
{
    /// <summary>Text came from the file's own text layer (digital PDF, DOCX, email body).</summary>
    Native,
    /// <summary>Text recognised by the local Tesseract LSTM engine.</summary>
    Tesseract,
    /// <summary>Text transcribed by a local (or optional cloud) vision language model.</summary>
    VisionLlm,
    /// <summary>No text could be produced for the page.</summary>
    None
}

/// <summary>One logical page of extracted text. Confidence is 0..1.</summary>
public sealed record ExtractedPage(
    int PageNumber,
    string Text,
    double Confidence,
    ExtractionEngine Engine,
    IReadOnlyList<string> Warnings);

public sealed record EmailMetadata(
    string? From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string? Subject,
    DateTimeOffset? Date,
    string? MessageId);

public sealed record ExtractionResult(
    string FileName,
    string ContentType,
    string Sha256,
    string DetectedFormat,
    IReadOnlyList<ExtractedPage> Pages,
    EmailMetadata? Email,
    IReadOnlyList<ExtractionResult> Attachments,
    double OverallConfidence,
    long ElapsedMs)
{
    /// <summary>
    /// Flattens this result and all attachments into a single page list with continuous page numbers.
    /// Attachment pages are prefixed with a marker so citations stay traceable.
    /// </summary>
    public IReadOnlyList<ExtractedPage> FlattenPages()
    {
        var pages = new List<ExtractedPage>(Pages);
        var next = Pages.Count == 0 ? 1 : Pages.Max(p => p.PageNumber) + 1;
        foreach (var attachment in Attachments)
        {
            foreach (var page in attachment.FlattenPages())
            {
                var text = $"[Attachment: {attachment.FileName} — page {page.PageNumber}]\n{page.Text}";
                pages.Add(page with { PageNumber = next++, Text = text });
            }
        }
        return pages;
    }

    public string FullText()
    {
        var sb = new StringBuilder();
        foreach (var page in FlattenPages())
        {
            sb.Append("--- Page ").Append(page.PageNumber).AppendLine(" ---");
            sb.AppendLine(page.Text);
        }
        return sb.ToString();
    }
}
