using System.Runtime.CompilerServices;
using LawHive.Contracts;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Imaging;
using LawHive.Extraction.Api.Ocr;
using LawHive.Extraction.Api.Text;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace LawHive.Extraction.Api.Extractors;

/// <summary>
/// Page-by-page PDF extraction. Pages with a trustworthy text layer are read natively (exact, instant);
/// scanned or garbled pages are rasterised with PDFium and OCR'd in parallel while the next page renders.
/// </summary>
public sealed class PdfExtractor(IPdfRasterizer rasterizer, OcrPipeline ocr, IOptions<ExtractionOptions> options, ILogger<PdfExtractor> logger)
    : IDocumentExtractor
{
    private readonly ExtractionOptions _options = options.Value;

    public IReadOnlySet<FileFormat> Formats { get; } = new HashSet<FileFormat> { FileFormat.Pdf };

    public async Task<ExtractorOutput> ExtractAsync(ExtractionInput input, CancellationToken cancellationToken)
    {
        var native = ReadTextLayer(input.Bytes, out var textLayerWarning);

        // Only spin up PDFium when some page actually needs rasterising.
        IRasterizedPdf? raster = native is null ? rasterizer.Open(input.Bytes, _options.RenderDpi) : null;
        try
        {
            return await ExtractPagesAsync(input, native, textLayerWarning, () => raster ??= rasterizer.Open(input.Bytes, _options.RenderDpi), cancellationToken);
        }
        finally
        {
            raster?.Dispose();
        }
    }

    private async Task<ExtractorOutput> ExtractPagesAsync(
        ExtractionInput input, List<string?>? native, string? textLayerWarning, Func<IRasterizedPdf> getRaster, CancellationToken cancellationToken)
    {
        var pageCount = native?.Count ?? getRaster().PageCount;
        var pages = new ExtractedPage?[pageCount];
        var ocrIndexes = new List<int>();

        for (var i = 0; i < pageCount; i++)
        {
            var text = native is not null && i < native.Count ? native[i] : null;
            if (!input.ForceOcr && IsUsableTextLayer(text))
            {
                var warnings = textLayerWarning is null ? Array.Empty<string>() : [textLayerWarning];
                pages[i] = new ExtractedPage(i + 1, TextNormalizer.Normalize(text), 1.0, ExtractionEngine.Native, warnings);
            }
            else
            {
                ocrIndexes.Add(i);
            }
        }

        if (ocrIndexes.Count > 0)
        {
            logger.LogInformation("{File}: {Native} native page(s), {Ocr} page(s) need OCR ({Pipeline})",
                input.FileName, pageCount - ocrIndexes.Count, ocrIndexes.Count, ocr.Describe());

            await Parallel.ForEachAsync(
                RenderAsync(getRaster(), ocrIndexes, cancellationToken),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _options.MaxParallelPages), CancellationToken = cancellationToken },
                async (rendered, ct) =>
                {
                    pages[rendered.Index] = rendered.Image is null
                        ? new ExtractedPage(rendered.Index + 1, "", 0, ExtractionEngine.None, [$"Page could not be rendered: {rendered.Error}"])
                        : await ocr.RecognizePageAsync(rendered.Index + 1, rendered.Image, ct);
                });
        }

        return new ExtractorOutput(pages.Select((p, i) => p ?? new ExtractedPage(i + 1, "", 0, ExtractionEngine.None, ["Page not processed"])).ToList());
    }

    private static async IAsyncEnumerable<(int Index, byte[]? Image, string? Error)> RenderAsync(
        IRasterizedPdf raster, IReadOnlyList<int> indexes, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var index in indexes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (int, byte[]?, string?) item;
            try
            {
                item = (index, await Task.Run(() => raster.RenderPage(index), cancellationToken), null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                item = (index, null, ex.Message);
            }
            yield return item;
        }
    }

    private List<string?>? ReadTextLayer(byte[] bytes, out string? warning)
    {
        warning = null;
        try
        {
            using var document = PdfDocument.Open(bytes);
            var result = new List<string?>(document.NumberOfPages);
            foreach (var page in document.GetPages())
            {
                try
                {
                    result.Add(ContentOrderTextExtractor.GetText(page));
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Text layer unreadable on page {Page}", page.Number);
                    result.Add(null);
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "PDF text layer could not be parsed; falling back to OCR for all pages");
            warning = "PDF structure damaged — text recovered by OCR";
            return null;
        }
    }

    internal bool IsUsableTextLayer(string? text)
    {
        var (letters, garbage) = TextNormalizer.Quality(text);
        return letters >= _options.MinNativeLetters && garbage < 0.10;
    }
}
