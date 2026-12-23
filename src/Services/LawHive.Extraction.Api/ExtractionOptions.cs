namespace LawHive.Extraction.Api;

public sealed class ExtractionOptions
{
    public const string Section = "Extraction";

    /// <summary>Folder holding Tesseract *.traineddata files (relative to the app folder or absolute).</summary>
    public string TessDataPath { get; set; } = "tessdata";

    /// <summary>Tesseract languages, e.g. "eng" or "eng+fra+deu".</summary>
    public string Languages { get; set; } = "eng";

    /// <summary>Upper bound on concurrently OCR'd pages (each holds a pooled Tesseract engine).</summary>
    public int MaxParallelPages { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>Resolution used when rasterising scanned PDF pages.</summary>
    public int RenderDpi { get; set; } = 300;

    /// <summary>A PDF page with fewer letters than this in its text layer is treated as scanned and OCR'd.</summary>
    public int MinNativeLetters { get; set; } = 30;

    /// <summary>Below this Tesseract confidence a second pass with Sauvola binarisation is attempted (for faded/stained paper).</summary>
    public double BinarizationRetryThreshold { get; set; } = 0.80;

    /// <summary>Below this confidence the page is re-transcribed by the vision model (if enabled).</summary>
    public double VisionFallbackThreshold { get; set; } = 0.65;

    /// <summary>Pages below this confidence are flagged for human verification.</summary>
    public double LowConfidenceThreshold { get; set; } = 0.80;

    public bool EnableVisionFallback { get; set; } = true;

    /// <summary>Allow the vision fallback to use a cloud provider when local vision is unavailable.</summary>
    public bool AllowCloudVision { get; set; }

    public int MaxAttachmentDepth { get; set; } = 3;

    public long MaxUploadBytes { get; set; } = 512L * 1024 * 1024;

    public int CacheEntries { get; set; } = 256;
}
