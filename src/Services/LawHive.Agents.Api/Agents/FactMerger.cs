using LawHive.Contracts;

namespace LawHive.Agents.Api.Agents;

/// <summary>Combines rule and LLM facts, collapsing duplicates while keeping the most reliable instance.</summary>
public static class FactMerger
{
    private static readonly HashSet<FactKind> RulePreferred = [FactKind.Date, FactKind.Amount, FactKind.CaseNumber, FactKind.Statute, FactKind.Contact];

    public static IReadOnlyList<ExtractedFact> Merge(IEnumerable<ExtractedFact> facts) =>
        facts
            .GroupBy(f => (f.DocumentId, f.Kind, Key: Key(f), Label: f.Source == "llm" ? f.Label.ToLowerInvariant() : ""))
            .Select(g => g
                .OrderByDescending(f => RulePreferred.Contains(f.Kind) && f.Source == "rule")
                .ThenByDescending(f => f.Confidence)
                .First())
            // A rule date and an LLM event on the same date are both kept: the event adds meaning to the date.
            .GroupBy(f => (f.DocumentId, f.Kind, Key: Key(f)))
            .SelectMany(g => g.Key.Kind is FactKind.Party or FactKind.Obligation or FactKind.Claim or FactKind.Event or FactKind.Deadline
                ? g
                : g.OrderByDescending(f => f.Source == "rule").ThenByDescending(f => f.Confidence).Take(1))
            .OrderBy(f => f.PageNumber)
            .ThenBy(f => f.Kind)
            .ToList();

    private static string Key(ExtractedFact f) =>
        new string((f.NormalizedValue ?? f.Value).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
}
