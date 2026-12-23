using System.Text.Json;
using LawHive.Contracts;
using LawHive.Documents.Api.Data;
using LawHive.ServiceDefaults;

namespace LawHive.Documents.Api;

internal static class Mapping
{
    public static CaseDto ToDto(this CaseEntity c, int documentCount) =>
        new(c.Id, c.Title, c.ClientName, c.MatterType, c.Description, c.CreatedAt, documentCount);

    public static DocumentDto ToDto(this DocumentEntity d, int factCount) =>
        new(d.Id, d.CaseId, d.FileName, d.ContentType, d.SizeBytes, d.Sha256, d.Status, d.Error, d.Warnings,
            d.DetectedFormat, d.DocumentType, d.DocumentDate, d.Summary, d.OcrConfidence, d.PageCount, d.LowConfidencePages,
            factCount, d.UploadedAt, d.ProcessedAt, d.ProcessingMs);

    public static ExtractedFact ToContract(this FactEntity f, string? documentName) =>
        new(f.Kind, f.Label, f.Value, f.Evidence, f.DocumentId, f.PageNumber, f.Confidence, f.Source, f.NormalizedValue, documentName);

    public static DraftDto ToDto(this DraftEntity d) =>
        new(d.Id, d.CaseId, d.DraftType, d.Title, d.Content,
            Deserialize<List<SourceRef>>(d.SourcesJson) ?? [],
            Deserialize<List<string>>(d.PlaceholdersJson) ?? [],
            Deserialize<VerificationReport>(d.VerificationJson) ?? VerificationReport.Empty,
            d.CreatedAt, d.UpdatedAt);

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, ServiceDefaultsExtensions.JsonOptions);

    public static T? Deserialize<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, ServiceDefaultsExtensions.JsonOptions);
}
