using System.Diagnostics;
using System.Security.Cryptography;
using LawHive.Contracts;
using LawHive.Extraction.Api.Extractors;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace LawHive.Extraction.Api;

/// <summary>
/// Entry point of the extraction microservice: detects the format, dispatches to the right extractor,
/// recursively extracts email attachments, lifts email headers out of scanned printouts and caches by content hash.
/// </summary>
public sealed class ExtractionService(
    IEnumerable<IDocumentExtractor> extractors,
    IMemoryCache cache,
    IOptions<ExtractionOptions> options,
    ILogger<ExtractionService> logger)
{
    private readonly IReadOnlyList<IDocumentExtractor> _extractors = extractors.ToList();

    public IEnumerable<string> SupportedFormats =>
        _extractors.SelectMany(e => e.Formats).Distinct().Select(f => f.ToString());

    public async Task<ExtractionResult> ExtractAsync(byte[] bytes, string fileName, string? contentType, bool forceOcr, CancellationToken cancellationToken)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var key = $"{sha}:{forceOcr}";
        if (cache.TryGetValue(key, out ExtractionResult? cached) && cached is not null)
        {
            logger.LogInformation("Extraction cache hit for {File} ({Sha})", fileName, sha[..12]);
            return cached with { FileName = fileName, ElapsedMs = 0 };
        }

        var result = await ExtractCoreAsync(bytes, sha, fileName, contentType, forceOcr, depth: 0, cancellationToken);
        cache.Set(key, result, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromHours(2) });
        return result;
    }

    private async Task<ExtractionResult> ExtractCoreAsync(
        byte[] bytes, string sha, string fileName, string? contentType, bool forceOcr, int depth, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var format = FormatDetector.Detect(bytes, fileName);
        var extractor = _extractors.FirstOrDefault(e => e.Formats.Contains(format));

        if (extractor is null)
        {
            var page = new ExtractedPage(1, "", 0, ExtractionEngine.None,
                [$"Unsupported file format ({format}{(string.IsNullOrEmpty(contentType) ? "" : ", " + contentType)}). Supported: {string.Join(", ", SupportedFormats)}"]);
            return new ExtractionResult(fileName, contentType ?? "application/octet-stream", sha, format.ToString(), [page], null, [], 0, sw.ElapsedMilliseconds);
        }

        ExtractorOutput output;
        try
        {
            output = await extractor.ExtractAsync(new ExtractionInput(bytes, fileName, contentType, format, forceOcr), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Extraction failed for {File} ({Format})", fileName, format);
            var page = new ExtractedPage(1, "", 0, ExtractionEngine.None, [$"Extraction failed: {ex.Message}"]);
            return new ExtractionResult(fileName, contentType ?? "application/octet-stream", sha, format.ToString(), [page], null, [], 0, sw.ElapsedMilliseconds);
        }

        // Scanned/printed emails: lift From/To/Sent/Subject from the OCR text.
        var email = output.Email;
        if (email is null && (format == FileFormat.Pdf || FormatDetector.IsImage(format)))
        {
            email = EmailHeaderDetector.TryDetect(output.Pages.FirstOrDefault()?.Text);
        }

        var attachments = new List<ExtractionResult>();
        if (output.Attachments is { Count: > 0 } files)
        {
            if (depth >= options.Value.MaxAttachmentDepth)
            {
                logger.LogWarning("Attachment depth limit reached for {File}; {Count} attachment(s) skipped", fileName, files.Count);
            }
            else
            {
                foreach (var file in files)
                {
                    var childSha = Convert.ToHexStringLower(SHA256.HashData(file.Bytes));
                    attachments.Add(await ExtractCoreAsync(file.Bytes, childSha, file.FileName, file.ContentType, forceOcr, depth + 1, ct));
                }
            }
        }

        var result = new ExtractionResult(
            fileName,
            contentType ?? GuessContentType(format),
            sha,
            format.ToString(),
            output.Pages,
            email,
            attachments,
            OverallConfidence(output.Pages),
            sw.ElapsedMilliseconds);

        logger.LogInformation("Extracted {File}: {Format}, {Pages} page(s), confidence {Confidence:P0}, {Attachments} attachment(s) in {Elapsed} ms",
            fileName, format, result.Pages.Count, result.OverallConfidence, attachments.Count, sw.ElapsedMilliseconds);
        return result;
    }

    /// <summary>Character-weighted mean confidence, so a near-empty page does not skew the document score.</summary>
    internal static double OverallConfidence(IReadOnlyList<ExtractedPage> pages)
    {
        double weighted = 0, total = 0;
        foreach (var p in pages)
        {
            var weight = Math.Max(1, p.Text.Length);
            weighted += p.Confidence * weight;
            total += weight;
        }
        return total == 0 ? 0 : Math.Round(weighted / total, 3);
    }

    private static string GuessContentType(FileFormat format) => format switch
    {
        FileFormat.Pdf => "application/pdf",
        FileFormat.Png => "image/png",
        FileFormat.Jpeg => "image/jpeg",
        FileFormat.Tiff => "image/tiff",
        FileFormat.Bmp => "image/bmp",
        FileFormat.Gif => "image/gif",
        FileFormat.Webp => "image/webp",
        FileFormat.Docx => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        FileFormat.Eml => "message/rfc822",
        FileFormat.Msg => "application/vnd.ms-outlook",
        FileFormat.Html => "text/html",
        FileFormat.Rtf => "application/rtf",
        FileFormat.Text => "text/plain",
        _ => "application/octet-stream"
    };
}
