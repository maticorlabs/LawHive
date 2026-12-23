using System.Net.Http.Headers;
using System.Net.Http.Json;
using LawHive.Contracts;
using LawHive.ServiceDefaults;

namespace LawHive.Documents.Api.Clients;

public interface IExtractionClient
{
    Task<ExtractionResult> ExtractAsync(byte[] content, string fileName, string contentType, bool forceOcr, CancellationToken ct);
}

public interface IIndexClient
{
    Task<IndexDocumentResponse> IndexAsync(IndexDocumentRequest request, CancellationToken ct);
    Task DeleteDocumentAsync(Guid caseId, Guid documentId, CancellationToken ct);
    Task DeleteCaseAsync(Guid caseId, CancellationToken ct);
}

public interface IAgentsClient
{
    Task<IntakeResponse> IntakeAsync(IntakeRequest request, CancellationToken ct);
}

public sealed class ExtractionClient(HttpClient http) : IExtractionClient
{
    public async Task<ExtractionResult> ExtractAsync(byte[] content, string fileName, string contentType, bool forceOcr, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var mt) ? mt : new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        using var response = await http.PostAsync($"api/extract?forceOcr={forceOcr.ToString().ToLowerInvariant()}", form, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ExtractionResult>(ServiceDefaultsExtensions.JsonOptions, ct))!;
    }
}

public sealed class IndexClient(HttpClient http) : IIndexClient
{
    public async Task<IndexDocumentResponse> IndexAsync(IndexDocumentRequest request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("api/index/documents", request, ServiceDefaultsExtensions.JsonOptions, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IndexDocumentResponse>(ServiceDefaultsExtensions.JsonOptions, ct))!;
    }

    public async Task DeleteDocumentAsync(Guid caseId, Guid documentId, CancellationToken ct)
    {
        using var response = await http.DeleteAsync($"api/index/cases/{caseId}/documents/{documentId}", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task DeleteCaseAsync(Guid caseId, CancellationToken ct)
    {
        using var response = await http.DeleteAsync($"api/index/cases/{caseId}", ct);
        response.EnsureSuccessStatusCode();
    }
}

public sealed class AgentsClient(HttpClient http) : IAgentsClient
{
    public async Task<IntakeResponse> IntakeAsync(IntakeRequest request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("api/agents/intake", request, ServiceDefaultsExtensions.JsonOptions, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IntakeResponse>(ServiceDefaultsExtensions.JsonOptions, ct))!;
    }
}
