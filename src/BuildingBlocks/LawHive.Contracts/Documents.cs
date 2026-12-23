using System.Text.Json.Serialization;

namespace LawHive.Contracts;

public sealed record CreateCaseRequest(string Title, string ClientName, string? MatterType, string? Description);

public sealed record CaseDto(
    Guid Id,
    string Title,
    string ClientName,
    string? MatterType,
    string? Description,
    DateTimeOffset CreatedAt,
    int DocumentCount);

[JsonConverter(typeof(JsonStringEnumConverter<DocumentStatus>))]
public enum DocumentStatus
{
    Queued,
    Extracting,
    Indexing,
    Analyzing,
    Ready,
    Failed
}

public sealed record DocumentDto(
    Guid Id,
    Guid CaseId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Sha256,
    DocumentStatus Status,
    string? Error,
    IReadOnlyList<string> Warnings,
    string? DetectedFormat,
    string? DocumentType,
    string? DocumentDate,
    string? Summary,
    double? OcrConfidence,
    int PageCount,
    IReadOnlyList<int> LowConfidencePages,
    int FactCount,
    DateTimeOffset UploadedAt,
    DateTimeOffset? ProcessedAt,
    long? ProcessingMs);

public sealed record DocumentTextDto(Guid DocumentId, string FileName, IReadOnlyList<ExtractedPage> Pages, EmailMetadata? Email);

public sealed record CaseFactsDto(Guid CaseId, IReadOnlyList<ExtractedFact> Facts, IReadOnlyList<DocumentSummaryDto> Documents);

public sealed record DocumentSummaryDto(Guid DocumentId, string FileName, string? DocumentType, string? DocumentDate, string? Summary, IReadOnlyList<string> Parties);

public sealed record DraftDto(
    Guid Id,
    Guid CaseId,
    string DraftType,
    string Title,
    string Content,
    IReadOnlyList<SourceRef> Sources,
    IReadOnlyList<string> Placeholders,
    VerificationReport Verification,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record UpdateDraftRequest(string Title, string Content);
