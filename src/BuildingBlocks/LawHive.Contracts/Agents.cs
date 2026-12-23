using System.Text.Json.Serialization;

namespace LawHive.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<FactKind>))]
public enum FactKind
{
    Party,
    Date,
    Amount,
    CaseNumber,
    Statute,
    Obligation,
    Deadline,
    Address,
    Contact,
    Event,
    Claim,
    Property,
    Other
}

/// <summary>
/// A single atomic fact pulled from a document, always tied to the verbatim evidence and page it came from.
/// </summary>
public sealed record ExtractedFact(
    FactKind Kind,
    string Label,
    string Value,
    string Evidence,
    Guid DocumentId,
    int PageNumber,
    double Confidence,
    string Source,
    string? NormalizedValue = null,
    string? DocumentName = null);

public sealed record DocumentProfile(
    string DocumentType,
    string? DocumentDate,
    IReadOnlyList<string> Parties,
    string Summary,
    string Language);

public sealed record AgentTrace(
    string Agent,
    string Model,
    long ElapsedMs,
    string Status,
    string? Note = null);

public sealed record IntakeRequest(
    Guid CaseId,
    Guid DocumentId,
    string DocumentName,
    IReadOnlyList<PageText> Pages);

public sealed record IntakeResponse(
    DocumentProfile Profile,
    IReadOnlyList<ExtractedFact> Facts,
    IReadOnlyList<AgentTrace> Trace);

/// <summary>A numbered source the agents may cite, e.g. [S3].</summary>
public sealed record SourceRef(
    string Tag,
    string ChunkId,
    Guid DocumentId,
    string DocumentName,
    int PageNumber,
    string Excerpt,
    double Score);

public sealed record TimelineEntry(
    string Date,
    string? NormalizedDate,
    string Event,
    Guid DocumentId,
    string? DocumentName,
    int PageNumber,
    string Evidence);

public sealed record CaseAnalysisRequest(Guid CaseId, string? Focus);

public sealed record CaseAnalysis(
    Guid CaseId,
    string Summary,
    IReadOnlyList<string> KeyIssues,
    IReadOnlyList<TimelineEntry> Timeline,
    IReadOnlyList<string> Strengths,
    IReadOnlyList<string> Risks,
    IReadOnlyList<string> MissingInformation,
    IReadOnlyList<SourceRef> Sources,
    VerificationReport Verification,
    IReadOnlyList<AgentTrace> Trace);

public sealed record AskRequest(Guid CaseId, string Question, IReadOnlyList<Guid>? DocumentIds = null);

public sealed record AskResponse(
    string Answer,
    IReadOnlyList<SourceRef> Sources,
    VerificationReport Verification,
    IReadOnlyList<AgentTrace> Trace);

public sealed record DraftRequest(
    Guid CaseId,
    string DraftType,
    string Instructions,
    IReadOnlyList<Guid>? DocumentIds = null,
    string? Tone = null,
    string? Jurisdiction = null);

public sealed record VerificationIssue(string Severity, string Sentence, string Problem);

public sealed record VerificationReport(
    int TotalStatements,
    int CitedStatements,
    int VerifiedCitations,
    int UnsupportedCitations,
    IReadOnlyList<VerificationIssue> Issues,
    double GroundingScore)
{
    public static VerificationReport Empty { get; } = new(0, 0, 0, 0, [], 1.0);
}

public sealed record DraftResponse(
    Guid DraftId,
    Guid CaseId,
    string DraftType,
    string Title,
    string Content,
    IReadOnlyList<SourceRef> Sources,
    IReadOnlyList<string> Placeholders,
    VerificationReport Verification,
    IReadOnlyList<AgentTrace> Trace,
    DateTimeOffset CreatedAt);

public sealed record DraftTemplateDto(string Key, string Title, string Description);
