using System.Collections.Concurrent;
using System.Diagnostics;
using LawHive.Contracts;
using LawHive.Index.Api.Chunking;
using LawHive.Index.Api.Search;
using LawHive.Index.Api.Storage;
using LawHive.Llm;
using Microsoft.Extensions.Options;

namespace LawHive.Index.Api;

/// <summary>
/// Owns chunking, embedding (local Ollama), persistence and hybrid retrieval. Each case is held in memory
/// as an immutable snapshot that is swapped atomically on change, so searches are lock-free and fast.
/// </summary>
public sealed class IndexService(
    IChunkStore store,
    IEmbeddingProvider embedder,
    IOptions<IndexOptions> options,
    ILogger<IndexService> logger)
{
    private readonly IndexOptions _options = options.Value;
    private readonly ConcurrentDictionary<Guid, Lazy<Task<CaseHolder>>> _cases = new();

    private sealed class CaseHolder
    {
        public volatile CaseSnapshot Snapshot = CaseSnapshot.Empty;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
    }

    public async Task<IndexDocumentResponse> IndexDocumentAsync(IndexDocumentRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();
        var pieces = LegalChunker.Chunk(request.Pages, _options.ChunkSize, _options.ChunkOverlap);

        float[][]? vectors = null;
        if (pieces.Count > 0)
        {
            try
            {
                vectors = await EmbedDocumentsAsync(request.DocumentName, pieces, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Embedding failed for {Document}; indexing lexically only", request.DocumentName);
                warnings.Add($"Semantic embeddings unavailable ({ex.Message}); document is searchable by keywords only.");
            }
        }

        var chunks = pieces.Select((p, i) => new IndexedChunk
        {
            Id = $"{request.DocumentId:N}-p{p.PageNumber}-c{p.Ordinal}",
            CaseId = request.CaseId,
            DocumentId = request.DocumentId,
            DocumentName = request.DocumentName,
            PageNumber = p.PageNumber,
            Ordinal = p.Ordinal,
            Text = p.Text,
            Confidence = p.Confidence,
            Vector = vectors?[i]
        }).ToList();

        await store.ReplaceDocumentAsync(request.CaseId, request.DocumentId, chunks, vectors is null ? null : embedder.Model, ct);

        var holder = await GetCaseAsync(request.CaseId, ct);
        await holder.WriteLock.WaitAsync(ct);
        try
        {
            var others = holder.Snapshot.Chunks.Where(c => c.DocumentId != request.DocumentId);
            holder.Snapshot = new CaseSnapshot(others.Concat(chunks).ToList());
        }
        finally
        {
            holder.WriteLock.Release();
        }

        logger.LogInformation("Indexed {Document}: {Chunks} chunks ({Mode}) in {Elapsed} ms",
            request.DocumentName, chunks.Count, vectors is null ? "lexical" : "hybrid", sw.ElapsedMilliseconds);
        return new IndexDocumentResponse(request.DocumentId, chunks.Count, vectors is not null, sw.ElapsedMilliseconds, warnings);
    }

    public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var snapshot = (await GetCaseAsync(request.CaseId, ct)).Snapshot;

        float[]? queryVector = null;
        if (snapshot.HasVectors)
        {
            try
            {
                var embedded = await embedder.EmbedAsync([_options.QueryPrefix + request.Query], ct);
                queryVector = VectorMath.Normalize(embedded[0]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Query embedding failed; falling back to lexical search");
            }
        }

        var filter = request.DocumentIds is { Count: > 0 } ids ? ids.ToHashSet() : null;
        var (hits, mode) = HybridSearcher.Search(snapshot, request.Query, queryVector, Math.Clamp(request.TopK, 1, 100), filter,
            new SearchTuning(_options.CandidatePool, _options.RrfK));
        return new SearchResponse(hits, mode, sw.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<ChunkDto>> GetChunksAsync(Guid caseId, Guid? documentId, CancellationToken ct)
    {
        var snapshot = (await GetCaseAsync(caseId, ct)).Snapshot;
        return snapshot.Chunks
            .Where(c => documentId is null || c.DocumentId == documentId)
            .OrderBy(c => c.DocumentName).ThenBy(c => c.PageNumber).ThenBy(c => c.Ordinal)
            .Select(c => new ChunkDto(c.Id, c.DocumentId, c.DocumentName, c.PageNumber, c.Ordinal, c.Text, c.Confidence))
            .ToList();
    }

    public async Task DeleteDocumentAsync(Guid caseId, Guid documentId, CancellationToken ct)
    {
        await store.DeleteDocumentAsync(caseId, documentId, ct);
        var holder = await GetCaseAsync(caseId, ct);
        await holder.WriteLock.WaitAsync(ct);
        try
        {
            holder.Snapshot = new CaseSnapshot(holder.Snapshot.Chunks.Where(c => c.DocumentId != documentId).ToList());
        }
        finally
        {
            holder.WriteLock.Release();
        }
    }

    public async Task DeleteCaseAsync(Guid caseId, CancellationToken ct)
    {
        await store.DeleteCaseAsync(caseId, ct);
        _cases.TryRemove(caseId, out _);
    }

    private async Task<float[][]> EmbedDocumentsAsync(string documentName, IReadOnlyList<TextChunk> pieces, CancellationToken ct)
    {
        var result = new float[pieces.Count][];
        var batch = Math.Max(1, _options.EmbeddingBatchSize);
        for (var start = 0; start < pieces.Count; start += batch)
        {
            var slice = pieces.Skip(start).Take(batch)
                // Context header makes chunks from different documents/pages distinguishable to the embedder.
                .Select(p => $"{_options.DocumentPrefix}[{documentName}, page {p.PageNumber}] {p.Text}")
                .ToList();
            var vectors = await embedder.EmbedAsync(slice, ct);
            for (var i = 0; i < vectors.Length; i++) result[start + i] = VectorMath.Normalize(vectors[i]);
        }
        return result;
    }

    private Task<CaseHolder> GetCaseAsync(Guid caseId, CancellationToken ct)
    {
        var lazy = _cases.GetOrAdd(caseId, id => new Lazy<Task<CaseHolder>>(async () =>
        {
            var chunks = await store.LoadCaseAsync(id, embedder.Model, CancellationToken.None);
            return new CaseHolder { Snapshot = new CaseSnapshot(chunks) };
        }));
        return lazy.Value.WaitAsync(ct);
    }
}
