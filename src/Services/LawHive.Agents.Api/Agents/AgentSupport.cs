using System.Diagnostics;
using System.Text;
using LawHive.Contracts;

namespace LawHive.Agents.Api.Agents;

public static class AgentTracing
{
    public static async Task<(T Result, AgentTrace Trace)> RunAsync<T>(string agent, string model, Func<Task<T>> work, Func<T, string?>? describe = null)
    {
        var sw = Stopwatch.StartNew();
        var result = await work();
        return (result, new AgentTrace(agent, model, sw.ElapsedMilliseconds, "ok", describe?.Invoke(result)));
    }
}

/// <summary>Rules injected into every generative agent's system prompt.</summary>
public static class GroundingRules
{
    public const string Text =
        """
        STRICT RULES — your output goes to a practising lawyer and must be precise:
        1. Use ONLY the FACTS and SOURCES provided. Never rely on outside knowledge for anything about this matter.
        2. Every sentence that states a fact (a name, date, amount, event, obligation, quotation or reference number) MUST end with its citation tag(s), e.g. [S2] or [F4][S1]. Only cite tags that appear in the context.
        3. Copy names, dates, amounts and reference numbers exactly as they are written in the sources.
        4. If information you need is not in the sources, do NOT guess or generalise. Write [[MISSING: exactly what is needed]] in its place.
        5. Be specific and concrete. Never use vague filler such as "various issues", "certain amounts" or "on a certain date".
        6. Do not invent case law, statutes or citations. General legal principles may be mentioned only when clearly framed as general law and without fabricated references.
        """;
}

/// <summary>Numbered context (facts [F#] and source excerpts [S#]) shared by analysis, Q&A and drafting agents.</summary>
public sealed class CaseContext
{
    public required CaseDto? Case { get; init; }
    public required IReadOnlyList<(string Tag, ExtractedFact Fact)> Facts { get; init; }
    public required IReadOnlyList<SourceRef> Sources { get; init; }
    public required IReadOnlyList<DocumentSummaryDto> Documents { get; init; }

    /// <summary>
    /// Everything the reader can click on: all retrieved excerpts [S#] plus the facts [F#] actually cited in
    /// <paramref name="generated"/>, each with document, page and verbatim evidence.
    /// </summary>
    public IReadOnlyList<SourceRef> CitableReferences(string generated)
    {
        var cited = Verification.CitationVerifier.CitedTags(generated);
        var facts = Facts
            .Where(f => cited.Contains(f.Tag))
            .Select(f => new SourceRef(f.Tag, "", f.Fact.DocumentId, f.Fact.DocumentName ?? "", f.Fact.PageNumber,
                $"{f.Fact.Kind} — {f.Fact.Label}: {f.Fact.Value}\n\nEvidence: \"{f.Fact.Evidence}\"", f.Fact.Confidence));
        return Sources.Concat(facts).ToList();
    }

    /// <summary>Tag → text used by the citation verifier.</summary>
    public IReadOnlyDictionary<string, string> SupportTexts()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Sources) map[s.Tag] = $"{s.DocumentName}\n{s.Excerpt}";
        foreach (var (tag, f) in Facts) map[tag] = $"{f.Label}: {f.Value} {f.NormalizedValue}\n{f.Evidence}\n{f.DocumentName}";
        return map;
    }

    public string Render()
    {
        var sb = new StringBuilder();
        if (Case is not null)
        {
            sb.Append("MATTER: ").Append(Case.Title).Append(" | Client: ").Append(Case.ClientName);
            if (!string.IsNullOrWhiteSpace(Case.MatterType)) sb.Append(" | Type: ").Append(Case.MatterType);
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(Case.Description)) sb.Append("Lawyer's note: ").AppendLine(Case.Description);
            sb.AppendLine();
        }

        if (Documents.Count > 0)
        {
            sb.AppendLine("DOCUMENTS ON FILE:");
            foreach (var d in Documents)
            {
                sb.Append("- ").Append(d.FileName);
                if (d.DocumentType is not null) sb.Append(" (").Append(d.DocumentType).Append(')');
                if (d.DocumentDate is not null) sb.Append(", dated ").Append(d.DocumentDate);
                sb.AppendLine();
            }
            sb.AppendLine();
        }

        sb.AppendLine("FACTS (machine-extracted and verified against the documents; cite as [F#]):");
        if (Facts.Count == 0) sb.AppendLine("(none)");
        foreach (var (tag, f) in Facts)
        {
            sb.Append('[').Append(tag).Append("] ").Append(f.Kind).Append(" — ").Append(f.Label).Append(": ").Append(f.Value);
            if (f.NormalizedValue is { } n && !string.Equals(n, f.Value, StringComparison.OrdinalIgnoreCase)) sb.Append(" (").Append(n).Append(')');
            sb.Append("  {").Append(f.DocumentName).Append(", p.").Append(f.PageNumber).AppendLine("}");
        }
        sb.AppendLine();

        sb.AppendLine("SOURCES (verbatim excerpts; cite as [S#]):");
        if (Sources.Count == 0) sb.AppendLine("(no matching passages found)");
        foreach (var s in Sources)
        {
            sb.Append('[').Append(s.Tag).Append("] ").Append(s.DocumentName).Append(", page ").Append(s.PageNumber).AppendLine();
            sb.AppendLine("\"\"\"");
            sb.AppendLine(s.Excerpt);
            sb.AppendLine("\"\"\"");
        }
        return sb.ToString();
    }

    private static readonly FactKind[] Priority =
    [
        FactKind.Party, FactKind.CaseNumber, FactKind.Amount, FactKind.Deadline, FactKind.Obligation, FactKind.Claim,
        FactKind.Date, FactKind.Event, FactKind.Property, FactKind.Address, FactKind.Statute, FactKind.Contact, FactKind.Other
    ];

    /// <summary>Chooses the most useful facts within budget: by kind priority, then confidence; duplicates collapsed.</summary>
    public static IReadOnlyList<(string Tag, ExtractedFact Fact)> SelectFacts(IEnumerable<ExtractedFact> facts, int max, IReadOnlyCollection<Guid>? documentIds)
    {
        return facts
            .Where(f => documentIds is null || documentIds.Count == 0 || documentIds.Contains(f.DocumentId))
            .GroupBy(f => (f.Kind, Key: (f.NormalizedValue ?? f.Value).Trim().ToLowerInvariant()))
            .Select(g => g.OrderByDescending(f => f.Confidence).First())
            .OrderBy(f => Array.IndexOf(Priority, f.Kind))
            .ThenByDescending(f => f.Confidence)
            .Take(max)
            .Select((f, i) => ($"F{i + 1}", f))
            .ToList();
    }
}
