namespace LawHive.Contracts;

public sealed record PageText(int PageNumber, string Text, double Confidence);

public sealed record IndexDocumentRequest(
    Guid CaseId,
    Guid DocumentId,
    string DocumentName,
    IReadOnlyList<PageText> Pages);

public sealed record IndexDocumentResponse(
    Guid DocumentId,
    int ChunkCount,
    bool Embedded,
    long ElapsedMs,
    IReadOnlyList<string> Warnings);

public sealed record SearchRequest(
    Guid CaseId,
    string Query,
    int TopK = 8,
    IReadOnlyList<Guid>? DocumentIds = null);

public sealed record SearchHit(
    string ChunkId,
    Guid DocumentId,
    string DocumentName,
    int PageNumber,
    string Text,
    double Score,
    double LexicalScore,
    double VectorScore,
    double OcrConfidence);

public sealed record SearchResponse(
    IReadOnlyList<SearchHit> Hits,
    string Mode,
    long ElapsedMs);

public sealed record ChunkDto(
    string ChunkId,
    Guid DocumentId,
    string DocumentName,
    int PageNumber,
    int Ordinal,
    string Text,
    double OcrConfidence);
