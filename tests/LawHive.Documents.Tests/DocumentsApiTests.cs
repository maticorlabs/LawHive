using LawHive.Tests.Shared;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using LawHive.Contracts;
using LawHive.Documents.Api.Clients;
using LawHive.Documents.Api.Export;
using LawHive.Documents.Api.Processing;
using LawHive.ServiceDefaults;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LawHive.Documents.Tests;

public sealed class FakeExtraction : IExtractionClient
{
    public Func<byte[], string, ExtractionResult>? Override { get; set; }

    public Task<ExtractionResult> ExtractAsync(byte[] content, string fileName, string contentType, bool forceOcr, CancellationToken ct)
    {
        if (Override is not null) return Task.FromResult(Override(content, fileName));
        var text = Encoding.UTF8.GetString(content);
        return Task.FromResult(new ExtractionResult(fileName, contentType, "sha", "Text",
            [new ExtractedPage(1, text, 0.72, ExtractionEngine.Tesseract, ["Low OCR confidence (72%) — verify against the original scan"])],
            null, [], 0.72, 5));
    }
}

public sealed class FakeIndex : IIndexClient
{
    public List<IndexDocumentRequest> Indexed { get; } = [];
    public List<Guid> DeletedCases { get; } = [];
    public Task<IndexDocumentResponse> IndexAsync(IndexDocumentRequest request, CancellationToken ct)
    {
        lock (Indexed) Indexed.Add(request);
        return Task.FromResult(new IndexDocumentResponse(request.DocumentId, 1, true, 1, []));
    }
    public Task DeleteDocumentAsync(Guid caseId, Guid documentId, CancellationToken ct) => Task.CompletedTask;
    public Task DeleteCaseAsync(Guid caseId, CancellationToken ct) { DeletedCases.Add(caseId); return Task.CompletedTask; }
}

public sealed class FakeAgents : IAgentsClient
{
    public bool Fail { get; set; }
    public Task<IntakeResponse> IntakeAsync(IntakeRequest request, CancellationToken ct)
    {
        if (Fail) throw new HttpRequestException("Ollama unavailable");
        return Task.FromResult(new IntakeResponse(
            new DocumentProfile("Legal Notice / Demand", "5 March 2024", ["Asha Rao (Landlord)"], "Notice demanding arrears.", "English"),
            [
                new ExtractedFact(FactKind.Amount, "Monetary amount", "$7,200", "demanding arrears of $7,200", request.DocumentId, 1, 0.7, "rule", "USD 7200.00"),
                new ExtractedFact(FactKind.Party, "Landlord", "Asha Rao", "Asha Rao (Landlord)", request.DocumentId, 1, 0.9, "llm")
            ],
            [new AgentTrace("Classifier", "fake", 1, "ok")]));
    }
}

public sealed class DocumentsApiFactory : WebApplicationFactory<Program>
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "lawhive-tests", Guid.NewGuid().ToString("N"));
    public FakeExtraction Extraction { get; } = new();
    public FakeIndex Index { get; } = new();
    public FakeAgents Agents { get; } = new();

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Documents:DatabasePath", Path.Combine(Root, "documents.db"));
        builder.UseSetting("Documents:StoragePath", Path.Combine(Root, "storage"));
        builder.UseSetting("Documents:Encryption:KeyFile", Path.Combine(Root, "keys", "storage.key"));
        builder.UseSetting("ServiceAuth:SigningKey", TestAuth.SigningKey);
        builder.ConfigureServices(s =>
        {
            s.AddSingleton<IExtractionClient>(Extraction);
            s.AddSingleton<IIndexClient>(Index);
            s.AddSingleton<IAgentsClient>(Agents);
        });
    }

    /// <summary>A client acting as <paramref name="userId"/> signed in at the gateway.</summary>
    public HttpClient ClientFor(string userId, string callingService = "gateway") => CreateClient().Authorize(callingService, userId);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public class DocumentsApiTests : IClassFixture<DocumentsApiFactory>
{
    private readonly DocumentsApiFactory _factory;
    private readonly HttpClient _client;
    private static readonly System.Text.Json.JsonSerializerOptions Json = ServiceDefaultsExtensions.JsonOptions;

    public DocumentsApiTests(DocumentsApiFactory factory)
    {
        _factory = factory;
        _client = factory.ClientFor("dev:alice");
    }

    private async Task<CaseDto> CreateCase(string title = "Rao v. Singh")
    {
        var response = await _client.PostAsJsonAsync("/api/cases", new CreateCaseRequest(title, "Asha Rao", "Rent arrears", null), Json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CaseDto>(Json))!;
    }

    private async Task<List<DocumentDto>> Upload(Guid caseId, string name, string content)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "files", name);
        var response = await _client.PostAsync($"/api/cases/{caseId}/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<DocumentDto>>(Json))!;
    }

    private async Task<DocumentDto> WaitForFinalStatus(Guid documentId)
    {
        for (var i = 0; i < 100; i++)
        {
            var doc = await _client.GetFromJsonAsync<DocumentDto>($"/api/documents/{documentId}", Json);
            if (doc!.Status is DocumentStatus.Ready or DocumentStatus.Failed) return doc;
            await Task.Delay(100);
        }
        throw new TimeoutException("Document did not finish processing");
    }

    [Fact]
    public async Task UploadRunsFullPipelineAndExposesFactsAndText()
    {
        var matter = await CreateCase();
        var uploaded = Assert.Single(await Upload(matter.Id, "notice.txt", "Notice served by Asha Rao demanding arrears of $7,200."));
        Assert.Equal(DocumentStatus.Queued, uploaded.Status);

        var doc = await WaitForFinalStatus(uploaded.Id);
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.Equal("Legal Notice / Demand", doc.DocumentType);
        Assert.Equal([1], doc.LowConfidencePages);
        Assert.Equal(2, doc.FactCount);
        Assert.Contains(doc.Warnings, w => w.StartsWith("p.1: Low OCR confidence"));
        Assert.Contains(_factory.Index.Indexed, r => r.DocumentId == doc.Id && r.Pages[0].Text.Contains("$7,200"));

        var facts = await _client.GetFromJsonAsync<CaseFactsDto>($"/api/cases/{matter.Id}/facts", Json);
        Assert.Equal(2, facts!.Facts.Count);
        Assert.All(facts.Facts, f => Assert.Equal("notice.txt", f.DocumentName));
        Assert.Equal("Notice demanding arrears.", Assert.Single(facts.Documents).Summary);

        var text = await _client.GetFromJsonAsync<DocumentTextDto>($"/api/documents/{doc.Id}/text", Json);
        Assert.Equal(ExtractionEngine.Tesseract, Assert.Single(text!.Pages).Engine);

        var original = await _client.GetByteArrayAsync($"/api/documents/{doc.Id}/file");
        Assert.Contains("$7,200", Encoding.UTF8.GetString(original));
    }

    [Fact]
    public async Task DuplicateUploadReturnsExistingDocument()
    {
        var matter = await CreateCase("Duplicate check");
        var first = Assert.Single(await Upload(matter.Id, "a.txt", "identical content"));
        var second = Assert.Single(await Upload(matter.Id, "copy-of-a.txt", "identical content"));
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task FileNamesCannotEscapeStorage()
    {
        var matter = await CreateCase("Traversal");
        var doc = Assert.Single(await Upload(matter.Id, "../../evil.txt", "content"));
        Assert.Equal("evil.txt", doc.FileName);
    }

    [Fact]
    public async Task AgentFailureStillLeavesSearchableDocument()
    {
        _factory.Agents.Fail = true;
        try
        {
            var matter = await CreateCase("Agents down");
            var doc = await WaitForFinalStatus(Assert.Single(await Upload(matter.Id, "x.txt", "some unique text for agents down")).Id);
            Assert.Equal(DocumentStatus.Ready, doc.Status);
            Assert.Contains(doc.Warnings, w => w.Contains("AI analysis unavailable"));
        }
        finally
        {
            _factory.Agents.Fail = false;
        }
    }

    [Fact]
    public async Task EmptyExtractionMarksDocumentFailed()
    {
        var matter = await CreateCase("Blank scan");
        _factory.Extraction.Override = (_, name) => new ExtractionResult(name, "image/png", "sha", "Png",
            [new ExtractedPage(1, "", 0, ExtractionEngine.None, ["No OCR engine could read this page"])], null, [], 0, 1);
        try
        {
            var doc = await WaitForFinalStatus(Assert.Single(await Upload(matter.Id, "blank.png", "blank-bytes-unique")).Id);
            Assert.Equal(DocumentStatus.Failed, doc.Status);
            Assert.Contains("No text", doc.Error);
        }
        finally
        {
            _factory.Extraction.Override = null;
        }
    }

    [Fact]
    public async Task DraftLifecycleAndWordExport()
    {
        var matter = await CreateCase("Drafts");
        var draft = new DraftResponse(Guid.NewGuid(), matter.Id, "demand-letter", "Letter of Demand — Drafts",
            "# Letter of Demand\nArrears of **$7,200** are due [S1].\nPay to [[MISSING: bank details]].\n| Date | Event |\n|---|---|\n| 2024-03-05 | Notice [S1] |",
            [new SourceRef("S1", "c1", Guid.NewGuid(), "notice.pdf", 1, "arrears of $7,200", 1)],
            ["bank details"], new VerificationReport(1, 1, 1, 0, [], 1.0), [], DateTimeOffset.UtcNow);

        Assert.Equal(HttpStatusCode.Created, (await _client.PostAsJsonAsync($"/api/cases/{matter.Id}/drafts", draft, Json)).StatusCode);
        var list = await _client.GetFromJsonAsync<List<DraftDto>>($"/api/cases/{matter.Id}/drafts", Json);
        var saved = Assert.Single(list!);
        Assert.Equal("S1", Assert.Single(saved.Sources).Tag);
        Assert.Equal(1.0, saved.Verification.GroundingScore);

        var updated = await _client.PutAsJsonAsync($"/api/drafts/{saved.Id}", new UpdateDraftRequest("Edited title", saved.Content + "\nEdited."), Json);
        Assert.Equal("Edited title", (await updated.Content.ReadFromJsonAsync<DraftDto>(Json))!.Title);

        var docx = await _client.GetByteArrayAsync($"/api/drafts/{saved.Id}/docx?clean=true");
        using var word = WordprocessingDocument.Open(new MemoryStream(docx), false);
        var text = word.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("Arrears of $7,200 are due.", text);
        Assert.DoesNotContain("[S1]", text);
        Assert.Contains("MISSING: bank details", text);
        Assert.Single(word.MainDocumentPart.Document.Body.Elements<DocumentFormat.OpenXml.Wordprocessing.Table>());
    }

    [Fact]
    public async Task DeleteCaseRemovesEverythingAndCleansIndex()
    {
        var matter = await CreateCase("To delete");
        await Upload(matter.Id, "d.txt", "delete me please unique");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/cases/{matter.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/cases/{matter.Id}")).StatusCode);
        Assert.Contains(matter.Id, _factory.Index.DeletedCases);
    }

    [Fact]
    public async Task ValidationAndNotFound()
    {
        var bad = await _client.PostAsJsonAsync("/api/cases", new CreateCaseRequest("", "", null, null), Json);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/documents/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/cases/{Guid.NewGuid()}/facts")).StatusCode);
    }
}

public class UnitTests
{
    [Fact]
    public void PageWarningsAreGroupedAcrossPages()
    {
        var pages = Enumerable.Range(1, 3).Select(i => new ExtractedPage(i, "t", 0.5, ExtractionEngine.Tesseract, ["Low OCR confidence"])).ToList();
        Assert.Equal(["pp.1,2,3: Low OCR confidence"], DocumentProcessor.SummarizePageWarnings(pages));
    }

    [Fact]
    public void StripCitationsRemovesAllTagForms()
    {
        Assert.Equal("Rent is due. Paid.", DocxExporter.StripCitations("Rent is due [S1, S2]. Paid [F3][S4]."));
    }
}
