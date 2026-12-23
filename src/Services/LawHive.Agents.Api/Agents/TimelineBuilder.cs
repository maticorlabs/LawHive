using LawHive.Contracts;

namespace LawHive.Agents.Api.Agents;

/// <summary>Deterministic chronology from verified facts — no model involved, so every row is traceable.</summary>
public static class TimelineBuilder
{
    public static IReadOnlyList<TimelineEntry> Build(IEnumerable<ExtractedFact> facts, int max = 150)
    {
        var entries = facts
            .Where(f => f.Kind is FactKind.Date or FactKind.Deadline or FactKind.Event && f.NormalizedValue is { Length: 10 })
            .Select(f => new TimelineEntry(
                f.Kind == FactKind.Date ? f.Value : (f.NormalizedValue ?? f.Value),
                f.NormalizedValue,
                Describe(f),
                f.DocumentId,
                f.DocumentName,
                f.PageNumber,
                f.Evidence))
            .ToList();

        // Prefer the semantic (LLM) description when a rule date and an event share date + page.
        return entries
            .GroupBy(e => (e.NormalizedDate, e.DocumentId, e.PageNumber))
            .Select(g => g.OrderByDescending(e => e.Event.Length).First())
            .OrderBy(e => e.NormalizedDate, StringComparer.Ordinal)
            .ThenBy(e => e.DocumentName)
            .Take(max)
            .ToList();
    }

    private static string Describe(ExtractedFact f)
    {
        if (f.Kind == FactKind.Date && f.Source == "rule")
        {
            return f.Evidence.Length > 240 ? f.Evidence[..237] + "..." : f.Evidence;
        }
        var prefix = f.Kind == FactKind.Deadline ? "Deadline — " : "";
        return $"{prefix}{f.Label}: {f.Value}";
    }
}
