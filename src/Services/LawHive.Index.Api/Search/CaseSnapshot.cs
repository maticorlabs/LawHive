namespace LawHive.Index.Api.Search;

/// <summary>A stored chunk with its precomputed lexical statistics and (optional) normalised embedding.</summary>
public sealed class IndexedChunk
{
    public required string Id { get; init; }
    public required Guid CaseId { get; init; }
    public required Guid DocumentId { get; init; }
    public required string DocumentName { get; init; }
    public required int PageNumber { get; init; }
    public required int Ordinal { get; init; }
    public required string Text { get; init; }
    public required double Confidence { get; init; }
    public float[]? Vector { get; init; }

    private Dictionary<string, int>? _termFrequencies;
    private int _length = -1;

    public Dictionary<string, int> TermFrequencies
    {
        get
        {
            if (_termFrequencies is null) ComputeTerms();
            return _termFrequencies!;
        }
    }

    public int Length
    {
        get
        {
            if (_length < 0) ComputeTerms();
            return _length;
        }
    }

    private void ComputeTerms()
    {
        var tokens = Tokenizer.Tokenize(DocumentName + " " + Text);
        var tf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in tokens) tf[t] = tf.GetValueOrDefault(t) + 1;
        _termFrequencies = tf;
        _length = tokens.Count;
    }
}

/// <summary>
/// Immutable, search-ready view of one case: an inverted index for BM25 and the chunk vectors.
/// Rebuilt (cheaply) whenever documents change; readers never block writers.
/// </summary>
public sealed class CaseSnapshot
{
    public static CaseSnapshot Empty { get; } = new([]);

    public CaseSnapshot(IReadOnlyList<IndexedChunk> chunks)
    {
        Chunks = chunks;
        Postings = new Dictionary<string, List<(int Index, int Tf)>>(StringComparer.Ordinal);
        long totalLength = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            totalLength += chunk.Length;
            foreach (var (term, tf) in chunk.TermFrequencies)
            {
                if (!Postings.TryGetValue(term, out var list)) Postings[term] = list = [];
                list.Add((i, tf));
            }
        }
        AverageLength = chunks.Count == 0 ? 0 : (double)totalLength / chunks.Count;
        HasVectors = chunks.Any(c => c.Vector is not null);
    }

    public IReadOnlyList<IndexedChunk> Chunks { get; }
    public Dictionary<string, List<(int Index, int Tf)>> Postings { get; }
    public double AverageLength { get; }
    public bool HasVectors { get; }
}
