using LawHive.Contracts;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Ocr;
using Microsoft.Extensions.Options;

namespace LawHive.Extraction.Api.Extractors;

/// <summary>Scans and photos (PNG/JPEG/BMP/GIF/WebP) and multi-page TIFF (typical of fax and archive scanners).</summary>
public sealed class ImageExtractor(OcrPipeline ocr, IImageCodec codec, IOptions<ExtractionOptions> options) : IDocumentExtractor
{
    public IReadOnlySet<FileFormat> Formats { get; } = new HashSet<FileFormat>
    {
        FileFormat.Png, FileFormat.Jpeg, FileFormat.Tiff, FileFormat.Bmp, FileFormat.Gif, FileFormat.Webp
    };

    public async Task<ExtractorOutput> ExtractAsync(ExtractionInput input, CancellationToken cancellationToken)
    {
        IReadOnlyList<byte[]> images = input.Format == FileFormat.Tiff ? SplitTiffSafe(input.Bytes) : [input.Bytes];
        var pages = new ExtractedPage[images.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, images.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Value.MaxParallelPages), CancellationToken = cancellationToken },
            async (i, ct) => pages[i] = await ocr.RecognizePageAsync(i + 1, images[i], ct));
        return new ExtractorOutput(pages);
    }

    private IReadOnlyList<byte[]> SplitTiffSafe(byte[] tiff)
    {
        try
        {
            var pages = codec.SplitTiff(tiff);
            return pages.Count > 0 ? pages : [tiff];
        }
        catch
        {
            return [tiff];
        }
    }
}
