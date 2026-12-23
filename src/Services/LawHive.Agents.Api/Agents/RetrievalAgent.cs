using System.Text.Json.Nodes;
using LawHive.Agents.Api.Clients;
using LawHive.Contracts;
using LawHive.Llm;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Api.Agents;

/// <summary>
/// Research agent: plans several targeted search queries for a task (names, clauses, events, amounts), runs them in
/// parallel against the hybrid index, and fuses the results into a numbered, de-duplicated source list.
/// </summary>
public sealed class RetrievalAgent(ILlmClient llm, IIndexClient index, IOptions<AgentsOptions> options, ILogger<RetrievalAgent> logger)
{
    public const string Name = "Researcher";

    private static readonly JsonNode Schema = JsonNode.Parse(
        """
        { "type": "object", "properties": { "queries": { "type": "array", "items": { "type": "string" } } }, "required": ["queries"] }
        """)!;

    private sealed record Plan(List<string>? Queries);

    public async Task<(IReadOnlyList<SourceRef> Sources, AgentTrace Trace)> RetrieveAsync(
        Guid caseId, string task, string? matterHint, IReadOnlyList<Guid>? documentIds, CancellationToken ct)
    {
        var o = options.Value;
        var queries = new List<string> { Truncate(task, 400) };
        string plannerNote;
        try
        {
            var plan = await llm.CompleteJsonAsync<Plan>(new LlmRequest
            {
                Tier = o.PlannerTier,
                JsonSchema = Schema,
                MaxTokens = 300,
                Messages =
                [
                    LlmMessage.System(
                        """
                        You plan document searches for a lawyer. Given a task, write 3 to 5 short, specific search queries
                        that would find the passages needed in the client's documents: parties, key clauses, dates, amounts,
                        events, notices, obligations, breaches. Use concrete legal terms. JSON only: {"queries": [...]}.
                        """),
                    LlmMessage.User($"Matter: {matterHint}\nTask: {task}")
                ]
            }, ct);
            queries.AddRange((plan.Value.Queries ?? []).Where(q => !string.IsNullOrWhiteSpace(q)).Select(q => Truncate(q.Trim(), 200)).Take(5));
            plannerNote = $"{queries.Count} queries";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Query planning failed; searching with the task text only");
            plannerNote = "planner unavailable, 1 query";
        }

        queries = queries.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return await AgentTracing.RunAsync(Name, llm.DescribeModel(o.PlannerTier), async () =>
        {
            var responses = await Task.WhenAll(queries.Select(q => SafeSearch(new SearchRequest(caseId, q, o.RetrievalTopK, documentIds), ct)));
            return Fuse(responses, o.MaxSources);
        }, sources => $"{plannerNote} → {sources.Count} sources");
    }

    private async Task<SearchResponse> SafeSearch(SearchRequest request, CancellationToken ct)
    {
        try
        {
            return await index.SearchAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Search failed for query {Query}", request.Query);
            return new SearchResponse([], "error", 0);
        }
    }

    /// <summary>Reciprocal-rank fusion across queries; chunks found by several queries rise to the top.</summary>
    internal static IReadOnlyList<SourceRef> Fuse(IEnumerable<SearchResponse> responses, int max)
    {
        var scores = new Dictionary<string, (double Score, SearchHit Hit)>();
        foreach (var response in responses)
        {
            var rank = 0;
            foreach (var hit in response.Hits)
            {
                rank++;
                var add = 1.0 / (60 + rank);
                scores[hit.ChunkId] = scores.TryGetValue(hit.ChunkId, out var existing)
                    ? (existing.Score + add, existing.Hit)
                    : (add, hit);
            }
        }
        return scores.Values
            .OrderByDescending(v => v.Score)
            .Take(max)
            // Present sources in document order so the model reads them coherently.
            .OrderBy(v => v.Hit.DocumentName).ThenBy(v => v.Hit.PageNumber)
            .Select((v, i) => new SourceRef($"S{i + 1}", v.Hit.ChunkId, v.Hit.DocumentId, v.Hit.DocumentName, v.Hit.PageNumber, v.Hit.Text, Math.Round(v.Score, 4)))
            .ToList();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
