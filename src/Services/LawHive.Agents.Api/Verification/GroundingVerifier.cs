using LawHive.Contracts;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Api.Verification;

public sealed record GroundingResult(bool Grounded, double Coverage, int PageNumber, string? Reason);

/// <summary>
/// Anti-hallucination gate for extracted facts: the quoted evidence must actually occur in the document
/// (exactly or with ≥ threshold word coverage, tolerating OCR noise), and every number in the fact's value
/// must appear in that evidence. Facts with a wrong page number are re-anchored to the right page.
/// </summary>
public sealed class GroundingVerifier(IOptions<AgentsOptions> options)
{
    public GroundingResult Verify(ExtractedFact fact, IReadOnlyList<PageText> pages)
    {
        if (string.IsNullOrWhiteSpace(fact.Evidence)) return new(false, 0, fact.PageNumber, "No evidence quote");
        if (string.IsNullOrWhiteSpace(fact.Value)) return new(false, 0, fact.PageNumber, "Empty value");

        var threshold = options.Value.GroundingThreshold;
        var claimed = pages.FirstOrDefault(p => p.PageNumber == fact.PageNumber);
        var bestCoverage = claimed is null ? 0 : TextMatching.WindowCoverage(fact.Evidence, claimed.Text);
        var bestPage = fact.PageNumber;

        if (bestCoverage < threshold)
        {
            foreach (var page in pages)
            {
                if (page.PageNumber == fact.PageNumber) continue;
                var coverage = TextMatching.WindowCoverage(fact.Evidence, page.Text);
                if (coverage > bestCoverage)
                {
                    bestCoverage = coverage;
                    bestPage = page.PageNumber;
                }
            }
        }

        if (bestCoverage < threshold)
        {
            return new(false, bestCoverage, bestPage, $"Evidence not found in document (best coverage {bestCoverage:P0})");
        }

        // Numbers in the value (amounts, dates, case numbers) must be literally supported by the evidence.
        var evidenceNumbers = TextMatching.Numbers(fact.Evidence);
        var valueNumbers = TextMatching.Numbers(fact.Value);
        var unsupported = valueNumbers.Where(n => !evidenceNumbers.Contains(n)).ToList();
        if (unsupported.Count > 0)
        {
            return new(false, bestCoverage, bestPage, $"Value numbers {string.Join(", ", unsupported)} not in evidence");
        }

        return new(true, bestCoverage, bestPage, null);
    }

    /// <summary>Keeps only grounded facts, re-anchors page numbers and scales confidence by evidence coverage and OCR quality.</summary>
    public (IReadOnlyList<ExtractedFact> Kept, int Rejected) Filter(IEnumerable<ExtractedFact> facts, IReadOnlyList<PageText> pages)
    {
        var kept = new List<ExtractedFact>();
        var rejected = 0;
        foreach (var fact in facts)
        {
            var result = Verify(fact, pages);
            if (!result.Grounded)
            {
                rejected++;
                continue;
            }
            var ocr = pages.FirstOrDefault(p => p.PageNumber == result.PageNumber)?.Confidence ?? 1.0;
            kept.Add(fact with
            {
                PageNumber = result.PageNumber,
                Confidence = Math.Round(Math.Min(fact.Confidence, result.Coverage) * Math.Clamp(ocr, 0.3, 1.0), 3)
            });
        }
        return (kept, rejected);
    }
}
