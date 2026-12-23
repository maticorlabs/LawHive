using LawHive.Tests.Shared;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using LawHive.Contracts;
using LawHive.Extraction.Api;
using LawHive.Extraction.Api.Extractors;
using LawHive.Extraction.Api.Imaging;
using LawHive.Extraction.Api.Ocr;
using LawHive.ServiceDefaults;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;

namespace LawHive.Extraction.Tests;

public class ExtractionServiceTests
{
    private static ExtractionService Service() =>
        new([new PlainTextExtractor(), new EmailExtractor()],
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 }), Opts.Create(), NullLogger<ExtractionService>.Instance);

    [Fact]
    public async Task UnsupportedFormatReturnsExplanatoryPage()
    {
        var result = await Service().ExtractAsync([0, 1, 2, 0, 3], "blob.bin", null, false, default);
        Assert.Equal("Unknown", result.DetectedFormat);
        Assert.Contains("Unsupported file format", Assert.Single(result.Pages).Warnings[0]);
        Assert.Equal(0, result.OverallConfidence);
    }

    [Fact]
    public async Task ExtractsEmailAttachmentsRecursivelyAndFlattensPages()
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("a@x.com"));
        message.To.Add(MailboxAddress.Parse("b@y.com"));
        message.Subject = "Contract";
        var body = new BodyBuilder { TextBody = "See attached." };
        body.Attachments.Add("terms.txt", Encoding.UTF8.GetBytes("Term 1\fTerm 2"), new ContentType("text", "plain"));
        message.Body = body.ToMessageBody();
        using var ms = new MemoryStream();
        message.WriteTo(ms);

        var result = await Service().ExtractAsync(ms.ToArray(), "mail.eml", "message/rfc822", false, default);

        var attachment = Assert.Single(result.Attachments);
        Assert.Equal(2, attachment.Pages.Count);
        var flat = result.FlattenPages();
        Assert.Equal([1, 2, 3], flat.Select(p => p.PageNumber));
        Assert.StartsWith("[Attachment: terms.txt — page 2]", flat[2].Text);
    }

    [Fact]
    public async Task CachesByContentHash()
    {
        var service = Service();
        var bytes = Encoding.UTF8.GetBytes("same content");
        var first = await service.ExtractAsync(bytes, "a.txt", null, false, default);
        var second = await service.ExtractAsync(bytes, "b.txt", null, false, default);
        Assert.Equal(first.Sha256, second.Sha256);
        Assert.Equal("b.txt", second.FileName);
        Assert.Equal(0, second.ElapsedMs);
    }

    [Fact]
    public void OverallConfidenceIsCharacterWeighted()
    {
        var pages = new[]
        {
            new ExtractedPage(1, new string('a', 900), 1.0, ExtractionEngine.Native, []),
            new ExtractedPage(2, new string('b', 100), 0.5, ExtractionEngine.Tesseract, [])
        };
        Assert.Equal(0.95, ExtractionService.OverallConfidence(pages), 3);
    }
}

/// <summary>A real Tesseract run on a rendered page. Runs only when tessdata is installed (scripts/setup-models.ps1).</summary>
public sealed class RequiresTessdataFact : FactAttribute
{
    public RequiresTessdataFact()
    {
        if (TesseractOcrEngine.ResolveDataPath(new ExtractionOptions()).Error is { } error) Skip = "Tesseract language data not installed: " + error;
    }
}

public class TesseractIntegrationTests
{
    [RequiresTessdataFact]
    public async Task RecognisesRenderedLegalText()
    {
        var pdf = TestPdfs.Build("NOTICE OF TERMINATION", "The Lessee shall vacate the premises", "on or before 30 June 2024.");
        using var raster = new DocnetPdfRasterizer().Open(pdf, 300);
        var image = raster.RenderPage(0);
        using var engine = new TesseractOcrEngine(Opts.Create(), NullLogger<TesseractOcrEngine>.Instance);

        var result = await engine.RecognizeAsync(image, default);

        Assert.Contains("NOTICE OF TERMINATION", result.Text);
        Assert.Contains("30 June 2024", result.Text);
        Assert.True(result.Confidence > 0.8, $"confidence {result.Confidence}");
    }
}

public class ExtractionApiTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private HttpClient Client() => factory.WithWebHostBuilder(b => b.UseSetting("ServiceAuth:SigningKey", TestAuth.SigningKey).ConfigureServices(s =>
    {
        s.AddSingleton<IOcrEngine>(new FakeOcrEngine());
        s.AddSingleton<IVisionOcrEngine>(new FakeVisionEngine(available: false));
    })).CreateClient().Authorize("documents", null);

    [Fact]
    public async Task ExtractEndpointReturnsPagesForUploadedFile()
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("Case No. CV-2024-0091\nThe claimant seeks £12,000."));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "claim.txt");

        var response = await Client().PostAsync("/api/extract", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ExtractionResult>(ServiceDefaultsExtensions.JsonOptions);
        Assert.Equal("Text", result!.DetectedFormat);
        Assert.Contains("£12,000", result.Pages[0].Text);
        Assert.Equal(64, result.Sha256.Length);
    }

    [Fact]
    public async Task CapabilitiesListsFormatsAndOcrStatus()
    {
        var json = await Client().GetStringAsync("/api/extract/capabilities");
        Assert.Contains("Pdf", json);
        Assert.Contains("\"available\":true", json);
    }

    [Fact]
    public async Task HealthEndpointResponds()
    {
        var response = await Client().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"service\":\"extraction\"", await response.Content.ReadAsStringAsync());
    }
}
