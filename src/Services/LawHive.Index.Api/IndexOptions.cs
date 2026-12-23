namespace LawHive.Index.Api;

public sealed class IndexOptions
{
    public const string Section = "Index";

    public string DatabasePath { get; set; } = "data/index.db";

    /// <summary>Target chunk size in characters. Chunks never cross page boundaries, so citations stay page-exact.</summary>
    public int ChunkSize { get; set; } = 1100;

    public int ChunkOverlap { get; set; } = 180;

    public int EmbeddingBatchSize { get; set; } = 32;

    /// <summary>Task prefixes for asymmetric embedding models such as nomic-embed-text.</summary>
    public string DocumentPrefix { get; set; } = "search_document: ";

    public string QueryPrefix { get; set; } = "search_query: ";

    /// <summary>Candidates taken from each retriever before reciprocal-rank fusion.</summary>
    public int CandidatePool { get; set; } = 60;

    public int RrfK { get; set; } = 60;
}
