using System.Text.RegularExpressions;
using LawHive.Contracts;
using LawHive.Llm;
using Microsoft.Extensions.Options;

namespace LawHive.Extraction.Api.Ocr;

/// <summary>
/// Vision-language-model transcription (e.g. qwen2.5vl via Ollama) for pages Tesseract struggles with:
/// handwriting, century-old typefaces, faded carbon copies, stamps and marginalia.
/// </summary>
public sealed partial class VisionLlmOcrEngine(ILlmClient llm, IImageCodec codec, IOptions<ExtractionOptions> options, ILogger<VisionLlmOcrEngine> logger)
    : IVisionOcrEngine
{
    internal const string SystemPrompt =
        """
        You are a meticulous archival transcriptionist working for a law firm.
        Transcribe ALL text visible in the image exactly as written, top to bottom, preserving line breaks.
        Rules:
        - Keep original spelling, archaic words, capitalisation, punctuation, numbers, dates and currency symbols exactly.
        - Do NOT summarise, translate, correct, reorder or explain anything.
        - Write [illegible] for any word you cannot read with confidence. Never guess names, numbers or dates.
        - Prefix handwritten passages with [handwritten] and transcribe stamps or seals as [stamp: ...].
        - Reproduce tables row by row with cells separated by " | ".
        Output only the transcription.
        """;

    [GeneratedRegex(@"\[illegible\]", RegexOptions.IgnoreCase)]
    private static partial Regex Illegible();

    public bool IsAvailable => options.Value.EnableVisionFallback;
    public string Description => $"Vision LLM ({llm.DescribeModel(ModelTier.Vision)})";

    public async Task<OcrResult> RecognizeAsync(byte[] image, CancellationToken cancellationToken)
    {
        var png = codec.EnsureModelCompatible(image);
        var response = await llm.CompleteAsync(new LlmRequest
        {
            Tier = ModelTier.Vision,
            Temperature = 0,
            MaxTokens = 4096,
            LocalOnly = !options.Value.AllowCloudVision,
            Messages =
            [
                LlmMessage.System(SystemPrompt),
                LlmMessage.User("Transcribe this document page.", [png])
            ]
        }, cancellationToken);

        var text = response.Content.Trim();
        var words = Math.Max(1, text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
        var illegible = Illegible().Matches(text).Count;
        // Vision models give no calibrated confidence; derive a conservative estimate from illegible markers.
        var confidence = Math.Clamp(0.88 - 2.0 * illegible / words, 0.30, 0.88);
        logger.LogInformation("Vision OCR via {Model}: {Words} words, {Illegible} illegible, {Elapsed} ms",
            response.Model, words, illegible, response.ElapsedMs);

        return new OcrResult(text, Math.Round(confidence, 3), ExtractionEngine.VisionLlm,
            [$"Transcribed by vision model {response.Provider}/{response.Model}" + (illegible > 0 ? $"; {illegible} illegible word(s) marked" : "")]);
    }
}
