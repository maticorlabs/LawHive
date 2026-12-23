using System.Net;
using System.Net.Http.Json;
using LawHive.Contracts;
using LawHive.ServiceDefaults;

namespace LawHive.Agents.Api.Clients;

public interface IIndexClient
{
    Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct);
}

public interface IDocumentsClient
{
    Task<CaseDto?> GetCaseAsync(Guid caseId, CancellationToken ct);
    Task<CaseFactsDto> GetCaseFactsAsync(Guid caseId, CancellationToken ct);
    Task SaveDraftAsync(DraftResponse draft, CancellationToken ct);
}

public sealed class IndexClient(HttpClient http) : IIndexClient
{
    public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("api/index/search", request, ServiceDefaultsExtensions.JsonOptions, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SearchResponse>(ServiceDefaultsExtensions.JsonOptions, ct))!;
    }
}

public sealed class DocumentsClient(HttpClient http) : IDocumentsClient
{
    public async Task<CaseDto?> GetCaseAsync(Guid caseId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"api/cases/{caseId}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CaseDto>(ServiceDefaultsExtensions.JsonOptions, ct);
    }

    public async Task<CaseFactsDto> GetCaseFactsAsync(Guid caseId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"api/cases/{caseId}/facts", ct);
        // Documents answers 404 both for missing cases and for cases the user may not access.
        if (response.StatusCode == HttpStatusCode.NotFound) throw new KeyNotFoundException($"Case {caseId} not found");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CaseFactsDto>(ServiceDefaultsExtensions.JsonOptions, ct))!;
    }

    public async Task SaveDraftAsync(DraftResponse draft, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"api/cases/{draft.CaseId}/drafts", draft, ServiceDefaultsExtensions.JsonOptions, ct);
        response.EnsureSuccessStatusCode();
    }
}
