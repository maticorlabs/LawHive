using LawHive.Contracts;
using LawHive.Extraction.Api;
using LawHive.Extraction.Api.Ocr;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace LawHive.Extraction.Tests;

public sealed class FakeOcrEngine(Func<byte[], OcrResult>? recognize = null, bool available = true) : IOcrEngine
{
    public int Calls { get; private set; }
    public bool IsAvailable { get; } = available;
    public string? UnavailableReason => IsAvailable ? null : "tessdata missing";
    public string Description => "fake-ocr";

    public Task<OcrResult> RecognizeAsync(byte[] image, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(recognize?.Invoke(image) ?? new OcrResult("recognised text", 0.95, ExtractionEngine.Tesseract, []));
    }
}

public sealed class FakeVisionEngine(Func<byte[], OcrResult>? recognize = null, bool available = true, Exception? fail = null) : IVisionOcrEngine
{
    public int Calls { get; private set; }
    public bool IsAvailable { get; } = available;
    public string Description => "fake-vision";

    public Task<OcrResult> RecognizeAsync(byte[] image, CancellationToken cancellationToken)
    {
        Calls++;
        if (fail is not null) throw fail;
        return Task.FromResult(recognize?.Invoke(image) ?? new OcrResult("vision text", 0.85, ExtractionEngine.VisionLlm, ["vision note"]));
    }
}

public static class TestPdfs
{
    /// <summary>Builds a PDF where each entry is a page; null entries are blank pages (simulating scans with no text layer).</summary>
    public static byte[] Build(params string?[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(PageSize.A4);
            if (text is null) continue;
            var y = 780.0;
            foreach (var line in text.Split('\n'))
            {
                page.AddText(line, 14, new PdfPoint(50, y), font);
                y -= 22;
            }
        }
        return builder.Build();
    }
}

public static class Opts
{
    public static IOptions<ExtractionOptions> Create(Action<ExtractionOptions>? configure = null)
    {
        var o = new ExtractionOptions { MaxParallelPages = 2 };
        configure?.Invoke(o);
        return Options.Create(o);
    }
}
