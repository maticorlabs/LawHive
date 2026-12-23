using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using LawHive.Agents.Api.Rules;
using LawHive.Contracts;
using LawHive.Llm;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Api.Agents;

/// <summary>
/// Semantic fact extraction (parties and roles, obligations, deadlines, claims, events, property). The document is
/// split into page-aligned batches processed in parallel; every fact must carry a verbatim evidence quote, which the
/// grounding verifier checks afterwards.
/// </summary>
public sealed class FactExtractionAgent(ILlmClient llm, IOptions<AgentsOptions> options, ILogger<FactExtractionAgent> logger)
{
    public const string Name = "FactExtractor";

    private static readonly JsonNode Schema = JsonNode.Parse(
        """
        {
          "type": "object",
          "properties": {
            "facts": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "kind": { "type": "string", "enum": ["Party","Obligation","Deadline","Event","Claim","Property","Address","Amount","Date","CaseNumber","Statute","Contact","Other"] },
                  "label": { "type": "string" },
                  "value": { "type": "string" },
                  "evidence": { "type": "string" },
                  "page": { "type": "integer" },
                  "date": { "type": ["string", "null"] }
                },
                "required": ["kind", "label", "value", "evidence", "page", "date"]
              }
            }
          },
          "required": ["facts"]
        }
        """)!;

    internal const string SystemPrompt =
        """
        You are a precise legal fact-extraction agent. Extract atomic facts that are EXPLICITLY stated in the text.
        For each fact return:
        - kind: Party | Obligation | Deadline | Event | Claim | Property | Address | Amount | Date | CaseNumber | Statute | Contact | Other
        - label: what the fact is, specific to this document (e.g. "Landlord", "Monthly rent", "Notice period", "Date of accident", "Alleged breach").
        - value: the fact itself, concise, using the document's exact names, numbers and dates.
        - evidence: an EXACT verbatim quote copied character-for-character from the text (one sentence, max 300 characters) that proves the fact.
        - page: the page number from the "=== Page N ===" marker where the evidence appears.
        - date: for Event/Deadline/Date facts, the date exactly as written in the text; otherwise null.
        Rules:
        - Never infer, assume, or paraphrase evidence. If a fact is not explicitly stated, leave it out.
        - Parties: include each person/organisation with their role (e.g. value "Meera Shah", label "Defendant").
        - Obligations and deadlines: who must do what, by when.
        - Prefer fewer, correct facts over many uncertain ones.
        Respond with JSON only: {"facts": [...]}.
        """;

    private sealed record LlmFact(string? Kind, string? Label, string? Value, string? Evidence, int Page, string? Date);
    private sealed record Output(List<LlmFact>? Facts);

    public async Task<(IReadOnlyList<ExtractedFact> Facts, AgentTrace Trace)> RunAsync(IntakeRequest request, CancellationToken ct)
    {
        var o = options.Value;
        var allBatches = Batch(request.Pages, o.FactBatchChars);
        var batches = o.MaxFactBatches > 0 && allBatches.Count > o.MaxFactBatches ? allBatches.Take(o.MaxFactBatches).ToList() : allBatches;
        var limitNote = batches.Count < allBatches.Count
            ? $"; LLM pass limited to the first {batches.Count} of {allBatches.Count} batches (through page {batches[^1][^1].PageNumber}) — rule extraction covered all pages"
            : "";
        var collected = new ConcurrentBag<ExtractedFact>();
        var failures = 0;

        var (_, trace) = await AgentTracing.RunAsync(Name, llm.DescribeModel(o.ExtractionTier), async () =>
        {
            await Parallel.ForEachAsync(batches, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, o.MaxParallelBatches), CancellationToken = ct },
                async (batch, token) =>
                {
                    try
                    {
                        foreach (var fact in await ExtractBatchAsync(request, batch, token)) collected.Add(fact);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref failures);
                        logger.LogWarning(ex, "Fact extraction batch failed for {Document}", request.DocumentName);
                    }
                });
            return collected.Count;
        }, count => $"{count} candidate facts from {batches.Count} batch(es)" + (failures > 0 ? $", {failures} failed" : "") + limitNote);

        if (failures == batches.Count && batches.Count > 0)
        {
            trace = trace with { Status = "failed" };
        }
        return (collected.ToList(), trace);
    }

    private async Task<IReadOnlyList<ExtractedFact>> ExtractBatchAsync(IntakeRequest request, IReadOnlyList<PageText> batch, CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var page in batch) sb.Append("=== Page ").Append(page.PageNumber).AppendLine(" ===").AppendLine(page.Text);

        var response = await llm.CompleteJsonAsync<Output>(new LlmRequest
        {
            Tier = options.Value.ExtractionTier,
            JsonSchema = Schema,
            MaxTokens = 3000,
            Messages = [LlmMessage.System(SystemPrompt), LlmMessage.User($"Document: {request.DocumentName}\n\n{sb}")]
        }, ct);

        var validPages = batch.Select(p => p.PageNumber).ToHashSet();
        var order = options.Value.DateOrder;
        return (response.Value.Facts ?? [])
            .Where(f => !string.IsNullOrWhiteSpace(f.Value) && !string.IsNullOrWhiteSpace(f.Evidence))
            .Select(f =>
            {
                var kind = Enum.TryParse<FactKind>(f.Kind, ignoreCase: true, out var k) ? k : FactKind.Other;
                var normalized = kind is FactKind.Date or FactKind.Deadline or FactKind.Event
                    ? DateNormalizer.TryNormalize(f.Date ?? f.Value, order)
                    : null;
                return new ExtractedFact(
                    kind,
                    string.IsNullOrWhiteSpace(f.Label) ? kind.ToString() : f.Label.Trim(),
                    f.Value!.Trim(),
                    f.Evidence!.Trim(),
                    request.DocumentId,
                    validPages.Contains(f.Page) ? f.Page : batch[0].PageNumber,
                    0.9,
                    "llm",
                    normalized,
                    request.DocumentName);
            })
            .ToList();
    }

    /// <summary>Groups pages into batches of at most <paramref name="maxChars"/>, splitting oversized pages on paragraph boundaries.</summary>
    internal static IReadOnlyList<IReadOnlyList<PageText>> Batch(IReadOnlyList<PageText> pages, int maxChars)
    {
        var parts = new List<PageText>();
        foreach (var page in pages.Where(p => !string.IsNullOrWhiteSpace(p.Text)))
        {
            if (page.Text.Length <= maxChars)
            {
                parts.Add(page);
                continue;
            }
            var current = new StringBuilder();
            foreach (var paragraph in page.Text.Split("\n\n"))
            {
                if (current.Length > 0 && current.Length + paragraph.Length + 2 > maxChars)
                {
                    parts.Add(page with { Text = current.ToString() });
                    current.Clear();
                }
                for (var start = 0; start < paragraph.Length; start += maxChars)
                {
                    var piece = paragraph.Substring(start, Math.Min(maxChars, paragraph.Length - start));
                    if (current.Length > 0 && current.Length + piece.Length > maxChars)
                    {
                        parts.Add(page with { Text = current.ToString() });
                        current.Clear();
                    }
                    if (current.Length > 0) current.Append("\n\n");
                    current.Append(piece);
                }
            }
            if (current.Length > 0) parts.Add(page with { Text = current.ToString() });
        }

        var batches = new List<IReadOnlyList<PageText>>();
        var batch = new List<PageText>();
        var size = 0;
        foreach (var part in parts)
        {
            if (batch.Count > 0 && size + part.Text.Length > maxChars)
            {
                batches.Add(batch);
                batch = [];
                size = 0;
            }
            batch.Add(part);
            size += part.Text.Length;
        }
        if (batch.Count > 0) batches.Add(batch);
        return batches;
    }
}
