using LawHive.Contracts;
using LawHive.Extraction.Api.Text;
using Microsoft.Extensions.Options;

namespace LawHive.Extraction.Api.Ocr;

/// <summary>
/// Tiered OCR: fast Tesseract first; pages whose confidence falls below the fallback threshold are
/// re-transcribed by the vision model. Every page carries its engine, confidence and review warnings,
/// so the lawyer always knows which text was machine-read with doubt.
/// </summary>
public sealed class OcrPipeline(IOcrEngine primary, IVisionOcrEngine vision, IOptions<ExtractionOptions> options, ILogger<OcrPipeline> logger)
{
    private readonly ExtractionOptions _options = options.Value;

    public string Describe() =>
        $"{(primary.IsAvailable ? primary.Description : "Tesseract unavailable")}" +
        $"{(vision.IsAvailable ? " → " + vision.Description + $" below {_options.VisionFallbackThreshold:P0}" : "")}";

    public async Task<ExtractedPage> RecognizePageAsync(int pageNumber, byte[] image, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        OcrResult? best = null;

        if (primary.IsAvailable)
        {
            try
            {
                best = await primary.RecognizeAsync(image, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Primary OCR failed on page {Page}", pageNumber);
                warnings.Add($"Tesseract failed: {ex.Message}");
            }
        }
        else if (primary.UnavailableReason is { } reason)
        {
            warnings.Add(reason);
        }

        if ((best is null || best.Confidence < _options.VisionFallbackThreshold) && vision.IsAvailable)
        {
            try
            {
                var transcribed = await vision.RecognizeAsync(image, cancellationToken);
                if (!string.IsNullOrWhiteSpace(transcribed.Text))
                {
                    if (best is not null)
                    {
                        var agreement = TokenAgreement(best.Text, transcribed.Text);
                        warnings.Add($"Tesseract confidence {best.Confidence:P0} below {_options.VisionFallbackThreshold:P0}; vision model used (agreement with Tesseract {agreement:P0})");
                        // Agreement between two independent engines is evidence the reading is right.
                        transcribed = transcribed with { Confidence = Math.Round(Math.Max(transcribed.Confidence, Math.Min(0.95, 0.5 + agreement / 2)), 3) };
                    }
                    best = transcribed;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Vision OCR fallback failed on page {Page}", pageNumber);
                warnings.Add($"Vision fallback unavailable: {ex.Message}");
            }
        }

        if (best is null)
        {
            warnings.Add("No OCR engine could read this page — manual review required");
            return new ExtractedPage(pageNumber, "", 0, ExtractionEngine.None, warnings);
        }

        warnings.AddRange(best.Notes);
        if (best.Confidence < _options.LowConfidenceThreshold)
        {
            warnings.Add($"Low OCR confidence ({best.Confidence:P0}) — verify against the original scan");
        }
        return new ExtractedPage(pageNumber, TextNormalizer.Normalize(best.Text), best.Confidence, best.Engine, warnings);
    }

    /// <summary>Share of word tokens two transcriptions have in common (Dice coefficient over token multisets).</summary>
    internal static double TokenAgreement(string a, string b)
    {
        static Dictionary<string, int> Bag(string s)
        {
            var bag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = t.Trim('.', ',', ';', ':', '"', '\'', '(', ')');
                if (token.Length == 0) continue;
                bag[token] = bag.GetValueOrDefault(token) + 1;
            }
            return bag;
        }
        var ba = Bag(a);
        var bb = Bag(b);
        var total = ba.Values.Sum() + bb.Values.Sum();
        if (total == 0) return 0;
        var common = ba.Sum(kv => Math.Min(kv.Value, bb.GetValueOrDefault(kv.Key)));
        return 2.0 * common / total;
    }
}
