using LawHive.Contracts;

namespace LawHive.Extraction.Api.Ocr;

public sealed record OcrResult(string Text, double Confidence, ExtractionEngine Engine, IReadOnlyList<string> Notes);

/// <summary>Primary (fast, deterministic) OCR engine.</summary>
public interface IOcrEngine
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
    string Description { get; }
    Task<OcrResult> RecognizeAsync(byte[] image, CancellationToken cancellationToken);
}

/// <summary>Slower, higher-recall OCR used for degraded, historic or handwritten pages.</summary>
public interface IVisionOcrEngine
{
    bool IsAvailable { get; }
    string Description { get; }
    Task<OcrResult> RecognizeAsync(byte[] image, CancellationToken cancellationToken);
}

/// <summary>Converts arbitrary raster bytes to PNG (vision models do not accept BMP/TIFF) and splits multi-page TIFFs.</summary>
public interface IImageCodec
{
    byte[] EnsureModelCompatible(byte[] image);
    IReadOnlyList<byte[]> SplitTiff(byte[] tiff);
}
