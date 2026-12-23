using LawHive.Tests.Shared;
using System.Net.Http.Json;
using LawHive.Contracts;
using LawHive.Index.Api;
using LawHive.Index.Api.Chunking;
using LawHive.Index.Api.Search;
using LawHive.Index.Api.Storage;
using LawHive.Llm;
using LawHive.ServiceDefaults;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LawHive.Index.Tests;

/// <summary>Deterministic bag-of-words "embedding": texts sharing words get similar vectors. Synonyms map together to mimic semantics.</summary>
public sealed class FakeEmbedder(bool fail = false) : IEmbeddingProvider
{
    private static readonly Dictionary<string, string> Synonyms = new()
    {
        ["vacate"] = "leave", ["quit"] = "leave", ["premises"] = "property", ["flat"] = "property", ["apartment"] = "property",
        ["money"] = "payment", ["rent"] = "payment", ["pay"] = "payment"
    };

    public int Calls { get; private set; }
    public string Model => "fake-embed";

    public Task<float[][]> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        Calls++;
        if (fail) throw new HttpRequestException("ollama down");
        return Task.FromResult(inputs.Select(Embed).ToArray());
    }

    private static float[] Embed(string text)
    {
        var v = new float[64];
        foreach (var raw in text.ToLowerInvariant().Split([' ', '.', ',', ':', '\n', '[', ']'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = Synonyms.GetValueOrDefault(raw, raw);
            v[(word.GetHashCode() & 0x7fffffff) % 64] += 1;
        }
        return v;
    }
}

public sealed class TempEnvironment : IHostEnvironment, IDisposable
{
    public string ContentRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "lawhive-tests", Guid.NewGuid().ToString("N"));
    public string EnvironmentName { get; set; } = "Test";
    public string ApplicationName { get; set; } = "tests";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public TempEnvironment() => Directory.CreateDirectory(ContentRootPath);
    public void Dispose() { try { Directory.Delete(ContentRootPath, true); } catch (IOException) { } }
}

public class LegalChunkerTests
{
    [Fact]
    public void ChunksNeverCrossPagesAndRespectSize()
    {
        var longPage = string.Join(" ", Enumerable.Range(1, 400).Select(i => $"Clause {i} applies."));
        var chunks = LegalChunker.Chunk([new PageText(1, longPage, 1), new PageText(2, "Short second page.", 0.9)], 500, 80);

        Assert.True(chunks.Count > 3);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= 600, $"chunk length {c.Text.Length}"));
        var last = chunks[^1];
        Assert.Equal(2, last.PageNumber);
        Assert.Equal("Short second page.", last.Text);
        Assert.Equal(0.9, last.Confidence);
    }

    [Fact]
    public void ConsecutiveChunksOverlap()
    {
        var text = string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"Paragraph {i}: the tenant covenants to keep the premises in repair."));
        var chunks = LegalChunker.Chunk([new PageText(1, text, 1)], 300, 60);
        for (var i = 1; i < chunks.Count; i++)
        {
            var tail = chunks[i - 1].Text[^20..];
            Assert.Contains(tail.Split(' ')[^1], chunks[i].Text);
        }
    }

    [Fact]
    public void DoesNotSplitOnLegalAbbreviations()
    {
        var sentences = LegalChunker.SplitSentences("See Case No. 45 of 2019 in Smith v. Jones. The Court held otherwise.").ToList();
        Assert.Equal(2, sentences.Count);
        Assert.Equal("See Case No. 45 of 2019 in Smith v. Jones.", sentences[0]);
    }

    [Fact]
    public void SkipsEmptyPages()
    {
        Assert.Empty(LegalChunker.Chunk([new PageText(1, "   ", 0)], 500, 50));
    }
}

public class TokenizerTests
{
    [Fact]
    public void KeepsIdentifiersAndTheirParts()
    {
        var tokens = Tokenizer.Tokenize("Case No. 2:23-cv-01234 under 42 U.S.C. §1983");
        Assert.Contains("2:23-cv-01234", tokens);
        Assert.Contains("01234", tokens);
        Assert.Contains("§1983", tokens);
        Assert.DoesNotContain("under", tokens.Where(t => t == "the"));
    }

    [Fact]
    public void RemovesStopWordsAndFoldsPlurals()
    {
        var tokens = Tokenizer.Tokenize("The parties signed the agreements");
        Assert.Equal(["party", "signed", "agreement"], tokens);
    }

    [Fact]
    public void IdentifiersContainDigits()
    {
        Assert.Equal(["cv-2024-0091", "12,000"], Tokenizer.Identifiers("claim cv-2024-0091 for 12,000 pounds").ToList());
    }
}

public class VectorMathTests
{
    [Fact]
    public void DotMatchesManualComputation()
    {
        var a = Enumerable.Range(1, 37).Select(i => (float)i).ToArray();
        var b = Enumerable.Range(1, 37).Select(i => 0.5f).ToArray();
        Assert.Equal(a.Sum() * 0.5f, VectorMath.Dot(a, b), 2);
    }

    [Fact]
    public void NormalizeProducesUnitVectorsAndBytesRoundTrip()
    {
        var n = VectorMath.Normalize([3f, 4f]);
        Assert.Equal(1f, VectorMath.Dot(n, n), 4);
        Assert.Equal(n, VectorMath.FromBytes(VectorMath.ToBytes(n)));
    }
}

public class HybridSearcherTests
{
    private static readonly Guid Doc1 = Guid.NewGuid();
    private static readonly Guid Doc2 = Guid.NewGuid();

    private static IndexedChunk Chunk(Guid doc, int page, string text, float[]? vector = null) => new()
    {
        Id = $"{doc:N}-p{page}", CaseId = Guid.Empty, DocumentId = doc, DocumentName = doc == Doc1 ? "lease.pdf" : "letter.pdf",
        PageNumber = page, Ordinal = 0, Text = text, Confidence = 1, Vector = vector is null ? null : VectorMath.Normalize(vector)
    };

    private static CaseSnapshot Snapshot() => new([
        Chunk(Doc1, 1, "The tenant shall pay monthly rent of $2,400 on the first day of each month.", [1, 0, 0]),
        Chunk(Doc1, 2, "Either party may terminate this lease on sixty days written notice.", [0, 1, 0]),
        Chunk(Doc2, 1, "Re: Case No. CV-2024-0091. We write regarding the outstanding arrears.", [0, 0, 1]),
        Chunk(Doc2, 2, "The landlord's agent inspected the property on 3 May 2024.", [0.2f, 0.2f, 0.9f])
    ]);

    [Fact]
    public void LexicalFindsExactCaseNumber()
    {
        var (hits, mode) = HybridSearcher.Search(Snapshot(), "CV-2024-0091", null, 3, null, new SearchTuning());
        Assert.Equal("lexical", mode);
        Assert.Equal(Doc2, hits[0].DocumentId);
        Assert.Equal(1, hits[0].PageNumber);
    }

    [Fact]
    public void VectorSignalRanksSemanticMatchWithoutSharedWords()
    {
        var (hits, mode) = HybridSearcher.Search(Snapshot(), "ending the tenancy", [0, 1, 0], 2, null, new SearchTuning());
        Assert.Equal("vector", mode); // no query word occurs in any chunk, so only the semantic retriever contributes
        Assert.Contains("terminate this lease", hits[0].Text);
    }

    [Fact]
    public void QuotedPhraseAndIdentifierBoostsWin()
    {
        var (hits, _) = HybridSearcher.Search(Snapshot(), "\"sixty days written notice\" rent", [1, 0, 0], 4, null, new SearchTuning());
        Assert.Contains("sixty days written notice", hits[0].Text);
    }

    [Fact]
    public void DocumentFilterRestrictsResults()
    {
        var (hits, _) = HybridSearcher.Search(Snapshot(), "rent notice arrears property", null, 10, new HashSet<Guid> { Doc2 }, new SearchTuning());
        Assert.NotEmpty(hits);
        Assert.All(hits, h => Assert.Equal(Doc2, h.DocumentId));
    }

    [Fact]
    public void EmptySnapshotOrQueryReturnsNothing()
    {
        Assert.Empty(HybridSearcher.Search(CaseSnapshot.Empty, "rent", null, 5, null, new SearchTuning()).Hits);
        Assert.Empty(HybridSearcher.Search(Snapshot(), "  ", null, 5, null, new SearchTuning()).Hits);
    }
}

public class IndexServiceTests : IDisposable
{
    private readonly TempEnvironment _env = new();
    private readonly IOptions<IndexOptions> _options = Options.Create(new IndexOptions { ChunkSize = 400, ChunkOverlap = 60 });

    private IndexService Service(IEmbeddingProvider embedder) =>
        new(new SqliteChunkStore(_options, _env), embedder, _options, NullLogger<IndexService>.Instance);

    private static IndexDocumentRequest Lease(Guid caseId, Guid docId) => new(caseId, docId, "lease.pdf",
    [
        new PageText(1, "This Lease is made on 1 January 2024 between Asha Rao (Landlord) and Vikram Singh (Tenant).", 1),
        new PageText(2, "The Tenant shall vacate the premises within 30 days of a termination notice.", 0.88)
    ]);

    [Fact]
    public async Task IndexesSearchesAndPersistsAcrossRestarts()
    {
        var caseId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var response = await Service(new FakeEmbedder()).IndexDocumentAsync(Lease(caseId, docId), default);
        Assert.Equal(2, response.ChunkCount);
        Assert.True(response.Embedded);

        // A fresh service instance (simulating a restart) must load chunks + vectors from SQLite.
        var restarted = Service(new FakeEmbedder());
        var result = await restarted.SearchAsync(new SearchRequest(caseId, "when must the tenant leave the flat?", 2), default);
        Assert.Equal("hybrid", result.Mode);
        Assert.Equal(2, result.Hits[0].PageNumber);
        Assert.Equal(0.88, result.Hits[0].OcrConfidence);
        Assert.Equal($"{docId:N}-p2-c0", result.Hits[0].ChunkId);
    }

    [Fact]
    public async Task FallsBackToLexicalWhenEmbeddingsUnavailable()
    {
        var caseId = Guid.NewGuid();
        var service = Service(new FakeEmbedder(fail: true));
        var response = await service.IndexDocumentAsync(Lease(caseId, Guid.NewGuid()), default);
        Assert.False(response.Embedded);
        Assert.Contains(response.Warnings, w => w.Contains("keywords only"));

        var result = await service.SearchAsync(new SearchRequest(caseId, "Vikram Singh", 1), default);
        Assert.Equal("lexical", result.Mode);
        Assert.Equal(1, result.Hits[0].PageNumber);
    }

    [Fact]
    public async Task ReindexingReplacesAndDeleteRemoves()
    {
        var caseId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var service = Service(new FakeEmbedder());
        await service.IndexDocumentAsync(Lease(caseId, docId), default);
        await service.IndexDocumentAsync(new IndexDocumentRequest(caseId, docId, "lease.pdf", [new PageText(1, "Replacement text only.", 1)]), default);
        Assert.Single(await service.GetChunksAsync(caseId, docId, default));

        await service.DeleteDocumentAsync(caseId, docId, default);
        Assert.Empty(await service.GetChunksAsync(caseId, null, default));
        Assert.Empty(await Service(new FakeEmbedder()).GetChunksAsync(caseId, null, default));
    }

    [Fact]
    public async Task CasesAreIsolated()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var service = Service(new FakeEmbedder());
        await service.IndexDocumentAsync(Lease(a, Guid.NewGuid()), default);
        Assert.Empty((await service.SearchAsync(new SearchRequest(b, "Tenant", 5), default)).Hits);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _env.Dispose();
    }
}

public class IndexApiTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), "lawhive-tests", Guid.NewGuid().ToString("N"), "index.db");

    [Fact]
    public async Task IndexThenSearchOverHttp()
    {
        var client = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Index:DatabasePath", _db);
            b.UseSetting("ServiceAuth:SigningKey", TestAuth.SigningKey);
            b.ConfigureServices(s => s.AddSingleton<IEmbeddingProvider>(new FakeEmbedder()));
        }).CreateClient().Authorize("agents", "dev:alice");
        var caseId = Guid.NewGuid();

        var indexed = await client.PostAsJsonAsync("/api/index/documents", new IndexDocumentRequest(caseId, Guid.NewGuid(), "notice.pdf",
            [new PageText(1, "NOTICE: payment of Rs. 5,00,000 is due by 15/08/2024 under clause 9.", 1)]), ServiceDefaultsExtensions.JsonOptions);
        indexed.EnsureSuccessStatusCode();

        var search = await client.PostAsJsonAsync("/api/index/search", new SearchRequest(caseId, "clause 9 payment due", 3), ServiceDefaultsExtensions.JsonOptions);
        var result = await search.Content.ReadFromJsonAsync<SearchResponse>(ServiceDefaultsExtensions.JsonOptions);
        Assert.Single(result!.Hits);
        Assert.Equal("notice.pdf", result.Hits[0].DocumentName);

        var bad = await client.PostAsJsonAsync("/api/index/search", new SearchRequest(caseId, "", 3), ServiceDefaultsExtensions.JsonOptions);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task IndexRejectsCallersThatAreNotBackendServices()
    {
        var factoryWithKey = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Index:DatabasePath", _db);
            b.UseSetting("ServiceAuth:SigningKey", TestAuth.SigningKey);
            b.ConfigureServices(s => s.AddSingleton<IEmbeddingProvider>(new FakeEmbedder()));
        });
        var request = new SearchRequest(Guid.NewGuid(), "anything", 3);

        // No token at all.
        var anonymous = await factoryWithKey.CreateClient().PostAsJsonAsync("/api/index/search", request, ServiceDefaultsExtensions.JsonOptions);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // A browser request relayed by the gateway must go through Agents/Documents (which enforce case access), not straight to the index.
        var viaGateway = await factoryWithKey.CreateClient().Authorize("gateway", "dev:alice")
            .PostAsJsonAsync("/api/index/search", request, ServiceDefaultsExtensions.JsonOptions);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, viaGateway.StatusCode);

        // Health stays open for probes.
        Assert.Equal(System.Net.HttpStatusCode.OK, (await factoryWithKey.CreateClient().GetAsync("/alive")).StatusCode);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path.GetDirectoryName(_db)!, true); } catch (IOException) { }
    }
}
