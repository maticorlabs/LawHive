using LawHive.Agents.Api;
using LawHive.Agents.Api.Clients;
using LawHive.Contracts;
using LawHive.Llm;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Tests;

/// <summary>Scripted LLM: picks a response by inspecting the system prompt, so each agent gets its own canned output.</summary>
public sealed class FakeLlm(Func<LlmRequest, string> respond) : ILlmClient
{
    public List<LlmRequest> Requests { get; } = [];

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(new LlmResponse(respond(request), "Fake", "fake-model", 1));
    }

    public async Task<LlmJsonResult<T>> CompleteJsonAsync<T>(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var response = await CompleteAsync(request, cancellationToken);
        if (!JsonOutput.TryDeserialize<T>(response.Content, out var value, out var error)) throw new LlmOutputException(error!, response.Content);
        return new LlmJsonResult<T>(value!, response);
    }

    public string DescribeModel(ModelTier tier) => $"Fake/{tier}";

    public static bool IsAgent(LlmRequest r, string marker) => r.Messages[0].Content.Contains(marker, StringComparison.OrdinalIgnoreCase);
}

public sealed class FakeIndex(params SearchHit[] hits) : IIndexClient
{
    public List<SearchRequest> Requests { get; } = [];

    public Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(new SearchResponse(hits, "hybrid", 1));
    }
}

public sealed class FakeDocuments(CaseDto? matter, IReadOnlyList<ExtractedFact>? facts = null) : IDocumentsClient
{
    public List<DraftResponse> Saved { get; } = [];
    public Task<CaseDto?> GetCaseAsync(Guid caseId, CancellationToken ct) => Task.FromResult(matter);
    public Task<CaseFactsDto> GetCaseFactsAsync(Guid caseId, CancellationToken ct) => Task.FromResult(new CaseFactsDto(caseId, facts ?? [], []));
    public Task SaveDraftAsync(DraftResponse draft, CancellationToken ct) { Saved.Add(draft); return Task.CompletedTask; }
}

public static class Opts
{
    public static IOptions<AgentsOptions> Create(Action<AgentsOptions>? configure = null)
    {
        var o = new AgentsOptions();
        configure?.Invoke(o);
        return Options.Create(o);
    }
}
