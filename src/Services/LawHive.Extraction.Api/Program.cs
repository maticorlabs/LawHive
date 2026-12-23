using LawHive.Extraction.Api;
using LawHive.Extraction.Api.Extractors;
using LawHive.Extraction.Api.Imaging;
using LawHive.Extraction.Api.Ocr;
using LawHive.Llm;
using LawHive.ServiceDefaults;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("extraction");

builder.Services.Configure<ExtractionOptions>(builder.Configuration.GetSection(ExtractionOptions.Section));
var maxUpload = builder.Configuration.GetValue<long?>("Extraction:MaxUploadBytes") ?? 512L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = maxUpload);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUpload);

builder.Services.AddLawHiveLlm(builder.Configuration);
builder.Services.AddMemoryCache(o => o.SizeLimit = builder.Configuration.GetValue<int?>("Extraction:CacheEntries") ?? 256);

builder.Services.AddSingleton<IOcrEngine, TesseractOcrEngine>();
builder.Services.AddSingleton<IImageCodec, LeptonicaImageCodec>();
builder.Services.AddSingleton<IVisionOcrEngine, VisionLlmOcrEngine>();
builder.Services.AddSingleton<IPdfRasterizer, DocnetPdfRasterizer>();
builder.Services.AddSingleton<OcrPipeline>();
builder.Services.AddSingleton<IDocumentExtractor, PdfExtractor>();
builder.Services.AddSingleton<IDocumentExtractor, ImageExtractor>();
builder.Services.AddSingleton<IDocumentExtractor, DocxExtractor>();
builder.Services.AddSingleton<IDocumentExtractor, EmailExtractor>();
builder.Services.AddSingleton<IDocumentExtractor, PlainTextExtractor>();
builder.Services.AddSingleton<ExtractionService>();

builder.Services.AddHealthChecks()
    .AddCheck<OcrHealthCheck>("ocr", HealthStatus.Degraded);

var app = builder.Build();
app.MapDefaultEndpoints();

app.MapPost("/api/extract", async (IFormFile file, [FromQuery] bool? forceOcr, ExtractionService service, CancellationToken ct) =>
    {
        if (file.Length == 0) return Results.Problem("Empty file", statusCode: StatusCodes.Status400BadRequest);
        using var ms = new MemoryStream((int)Math.Min(file.Length, int.MaxValue));
        await file.CopyToAsync(ms, ct);
        var result = await service.ExtractAsync(ms.ToArray(), file.FileName, file.ContentType, forceOcr ?? false, ct);
        return Results.Ok(result);
    })
    .DisableAntiforgery()
    .WithName("Extract")
    .WithSummary("Extracts text page-by-page from PDF, scans, images, DOCX, emails (.eml/.msg) and text files.");

app.MapGet("/api/extract/capabilities", (ExtractionService service, OcrPipeline pipeline, IOcrEngine ocr, IOptions<ExtractionOptions> options) => Results.Ok(new
    {
        formats = service.SupportedFormats,
        ocr = new { available = ocr.IsAvailable, reason = ocr.UnavailableReason, pipeline = pipeline.Describe() },
        options.Value.Languages,
        options.Value.RenderDpi,
        options.Value.VisionFallbackThreshold,
        options.Value.LowConfidenceThreshold
    }))
    .WithName("Capabilities");

app.Run();

public sealed class OcrHealthCheck(IOcrEngine ocr, OcrPipeline pipeline) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(ocr.IsAvailable
            ? HealthCheckResult.Healthy(pipeline.Describe())
            : HealthCheckResult.Degraded(ocr.UnavailableReason ?? "OCR unavailable"));
}

public partial class Program;
