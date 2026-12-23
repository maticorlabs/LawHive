using LawHive.Contracts;
using LawHive.Extraction.Api.Formats;

namespace LawHive.Extraction.Api.Extractors;

public sealed record ExtractionInput(byte[] Bytes, string FileName, string? ContentType, FileFormat Format, bool ForceOcr);

public sealed record EmbeddedFile(string FileName, string? ContentType, byte[] Bytes);

public sealed record ExtractorOutput(
    IReadOnlyList<ExtractedPage> Pages,
    EmailMetadata? Email = null,
    IReadOnlyList<EmbeddedFile>? Attachments = null);

public interface IDocumentExtractor
{
    IReadOnlySet<FileFormat> Formats { get; }
    Task<ExtractorOutput> ExtractAsync(ExtractionInput input, CancellationToken cancellationToken);
}
