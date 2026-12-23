using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using LawHive.Contracts;
using LawHive.Extraction.Api.Extractors;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Imaging;
using LawHive.Extraction.Api.Ocr;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace LawHive.Extraction.Tests;

public class DocxExtractorTests
{
    private static byte[] BuildDocx()
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(
                new Paragraph(new Run(new Text("LEASE AGREEMENT"))),
                new Paragraph(new Run(new Text("The Tenant shall pay rent of $2,400 monthly."))),
                new Paragraph(new Run(new Break { Type = BreakValues.Page }), new Run(new Text("Schedule A"))),
                new Table(new TableRow(
                    new TableCell(new Paragraph(new Run(new Text("Item")))),
                    new TableCell(new Paragraph(new Run(new Text("Deposit"))))))));
            main.Document.Save();
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task ExtractsParagraphsTablesAndPageBreaks()
    {
        var output = await new DocxExtractor().ExtractAsync(new ExtractionInput(BuildDocx(), "lease.docx", null, FileFormat.Docx, false), default);

        Assert.Equal(2, output.Pages.Count);
        Assert.Contains("rent of $2,400 monthly", output.Pages[0].Text);
        Assert.Contains("Schedule A", output.Pages[1].Text);
        Assert.Contains("Item | Deposit", output.Pages[1].Text);
        Assert.All(output.Pages, p => Assert.Equal(ExtractionEngine.Native, p.Engine));
    }
}

public class EmailExtractorTests
{
    private static byte[] BuildEml()
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Rajesh Gupta", "rajesh@apexbuild.in"));
        message.To.Add(new MailboxAddress("Priya Sharma", "priya@example.com"));
        message.Cc.Add(new MailboxAddress("Accounts", "accounts@apexbuild.in"));
        message.Subject = "Invoice 4471 overdue";
        message.Date = new DateTimeOffset(2024, 3, 4, 10, 15, 0, TimeSpan.Zero);
        var body = new BodyBuilder { TextBody = "Dear Priya,\nInvoice 4471 for $18,500 is now 30 days overdue." };
        body.Attachments.Add("invoice.txt", Encoding.UTF8.GetBytes("INVOICE 4471\nAmount due: $18,500"), new ContentType("text", "plain"));
        message.Body = body.ToMessageBody();
        using var ms = new MemoryStream();
        message.WriteTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task ExtractsHeadersBodyAndAttachments()
    {
        var output = await new EmailExtractor().ExtractAsync(new ExtractionInput(BuildEml(), "mail.eml", null, FileFormat.Eml, false), default);

        Assert.NotNull(output.Email);
        Assert.Contains("rajesh@apexbuild.in", output.Email!.From);
        Assert.Equal("Invoice 4471 overdue", output.Email.Subject);
        Assert.Equal(2024, output.Email.Date!.Value.Year);
        var page = Assert.Single(output.Pages);
        Assert.Contains("Subject: Invoice 4471 overdue", page.Text);
        Assert.Contains("30 days overdue", page.Text);
        Assert.Contains("Attachments: invoice.txt", page.Text);
        var attachment = Assert.Single(output.Attachments!);
        Assert.Equal("invoice.txt", attachment.FileName);
        Assert.Contains("Amount due", Encoding.UTF8.GetString(attachment.Bytes));
    }
}

public class PlainTextExtractorTests
{
    [Fact]
    public async Task SplitsPagesOnFormFeed()
    {
        var bytes = Encoding.UTF8.GetBytes("Page one text\fPage two text");
        var output = await new PlainTextExtractor().ExtractAsync(new ExtractionInput(bytes, "a.txt", null, FileFormat.Text, false), default);
        Assert.Equal(["Page one text", "Page two text"], output.Pages.Select(p => p.Text));
    }

    [Fact]
    public void DecodesLatin1WhenNotUtf8()
    {
        var bytes = Encoding.Latin1.GetBytes("Café £10");
        Assert.Equal("Café £10", PlainTextExtractor.Decode(bytes));
    }

    [Fact]
    public void ConvertsRtfToText()
    {
        var text = PlainTextExtractor.RtfToText(@"{\rtf1\ansi{\fonttbl{\f0 Times;}}\f0\fs24 Clause 1.\par The sum of \'a3500 is due.\par}");
        Assert.Contains("Clause 1.", text);
        Assert.Contains("The sum of £500 is due.", text);
        Assert.DoesNotContain("Times", text);
    }
}

public class OcrPipelineTests
{
    private static OcrPipeline Pipeline(IOcrEngine primary, IVisionOcrEngine vision) =>
        new(primary, vision, Opts.Create(o => { o.VisionFallbackThreshold = 0.65; o.LowConfidenceThreshold = 0.80; }), NullLogger<OcrPipeline>.Instance);

    [Fact]
    public async Task UsesTesseractWhenConfident()
    {
        var vision = new FakeVisionEngine();
        var page = await Pipeline(new FakeOcrEngine(), vision).RecognizePageAsync(1, [1], default);
        Assert.Equal(ExtractionEngine.Tesseract, page.Engine);
        Assert.Equal(0, vision.Calls);
        Assert.Empty(page.Warnings);
    }

    [Fact]
    public async Task FallsBackToVisionForDegradedPages()
    {
        var tesseract = new FakeOcrEngine(_ => new OcrResult("Tbe Lessee sha11 pay", 0.42, ExtractionEngine.Tesseract, []));
        var vision = new FakeVisionEngine(_ => new OcrResult("The Lessee shall pay", 0.80, ExtractionEngine.VisionLlm, []));

        var page = await Pipeline(tesseract, vision).RecognizePageAsync(3, [1], default);

        Assert.Equal(ExtractionEngine.VisionLlm, page.Engine);
        Assert.Equal("The Lessee shall pay", page.Text);
        Assert.Contains(page.Warnings, w => w.Contains("vision model used"));
    }

    [Fact]
    public async Task KeepsTesseractResultWhenVisionFails()
    {
        var tesseract = new FakeOcrEngine(_ => new OcrResult("faded text", 0.5, ExtractionEngine.Tesseract, []));
        var page = await Pipeline(tesseract, new FakeVisionEngine(fail: new HttpRequestException("model not installed"))).RecognizePageAsync(1, [1], default);

        Assert.Equal(ExtractionEngine.Tesseract, page.Engine);
        Assert.Contains(page.Warnings, w => w.Contains("Vision fallback unavailable"));
        Assert.Contains(page.Warnings, w => w.Contains("Low OCR confidence"));
    }

    [Fact]
    public async Task ReportsUnreadablePageWhenNoEngineAvailable()
    {
        var page = await Pipeline(new FakeOcrEngine(available: false), new FakeVisionEngine(available: false)).RecognizePageAsync(2, [1], default);
        Assert.Equal(ExtractionEngine.None, page.Engine);
        Assert.Equal(0, page.Confidence);
        Assert.Contains(page.Warnings, w => w.Contains("tessdata missing"));
        Assert.Contains(page.Warnings, w => w.Contains("manual review"));
    }

    [Theory]
    [InlineData("the lessee shall pay", "The Lessee shall pay.", 1.0)]
    [InlineData("a b c d", "w x y z", 0.0)]
    public void TokenAgreement(string a, string b, double expected)
    {
        Assert.Equal(expected, OcrPipeline.TokenAgreement(a, b), 2);
    }
}

public class PdfExtractorTests
{
    private sealed class FakeRasterizer : IPdfRasterizer
    {
        public List<int> Rendered { get; } = [];
        public IRasterizedPdf Open(byte[] pdf, int dpi) => new Doc(this);

        private sealed class Doc(FakeRasterizer owner) : IRasterizedPdf
        {
            public int PageCount => 3;
            public byte[] RenderPage(int pageIndex) { lock (owner.Rendered) owner.Rendered.Add(pageIndex); return [(byte)pageIndex]; }
            public void Dispose() { }
        }
    }

    [Fact]
    public async Task ReadsTextLayerNativelyAndOcrsOnlyScannedPages()
    {
        var pdf = TestPdfs.Build("AGREEMENT dated 5 March 2023 between Apex Builders Ltd and Priya Sharma.", null, "Signed by both parties in the presence of witnesses.");
        var rasterizer = new FakeRasterizer();
        var ocr = new FakeOcrEngine(img => new OcrResult($"scanned page {img[0] + 1}", 0.93, ExtractionEngine.Tesseract, []));
        var pipeline = new OcrPipeline(ocr, new FakeVisionEngine(available: false), Opts.Create(), NullLogger<OcrPipeline>.Instance);
        var extractor = new PdfExtractor(rasterizer, pipeline, Opts.Create(), NullLogger<PdfExtractor>.Instance);

        var output = await extractor.ExtractAsync(new ExtractionInput(pdf, "a.pdf", null, FileFormat.Pdf, false), default);

        Assert.Equal(3, output.Pages.Count);
        Assert.Equal(ExtractionEngine.Native, output.Pages[0].Engine);
        Assert.Contains("Apex Builders Ltd", output.Pages[0].Text);
        Assert.Equal(ExtractionEngine.Tesseract, output.Pages[1].Engine);
        Assert.Equal("scanned page 2", output.Pages[1].Text);
        Assert.Equal(ExtractionEngine.Native, output.Pages[2].Engine);
        Assert.Equal([1], rasterizer.Rendered);
    }

    [Fact]
    public async Task ForceOcrIgnoresTextLayer()
    {
        var pdf = TestPdfs.Build("A perfectly fine digital page with plenty of text.");
        var rasterizer = new FakeRasterizer();
        var pipeline = new OcrPipeline(new FakeOcrEngine(), new FakeVisionEngine(available: false), Opts.Create(), NullLogger<OcrPipeline>.Instance);
        var output = await new PdfExtractor(rasterizer, pipeline, Opts.Create(), NullLogger<PdfExtractor>.Instance)
            .ExtractAsync(new ExtractionInput(pdf, "a.pdf", null, FileFormat.Pdf, ForceOcr: true), default);

        Assert.Equal(ExtractionEngine.Tesseract, Assert.Single(output.Pages).Engine);
    }

    [Fact]
    public void DocnetRasterizer_RendersRealPdfPageToBmp()
    {
        var pdf = TestPdfs.Build("Rendered by PDFium");
        using var doc = new DocnetPdfRasterizer().Open(pdf, 100);
        Assert.Equal(1, doc.PageCount);
        var bmp = doc.RenderPage(0);
        Assert.Equal((byte)'B', bmp[0]);
        Assert.Equal((byte)'M', bmp[1]);
        var width = BitConverter.ToInt32(bmp, 18);
        Assert.InRange(width, 800, 850); // A4 = 595pt → ~826 px at 100 DPI
    }
}
