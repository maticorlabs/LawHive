using LawHive.Contracts;
using LawHive.Index.Api;
using LawHive.Index.Api.Storage;
using LawHive.Llm;
using LawHive.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("index");

builder.Services.Configure<IndexOptions>(builder.Configuration.GetSection(IndexOptions.Section));
builder.Services.AddLawHiveLlm(builder.Configuration);
builder.Services.AddSingleton<IChunkStore, SqliteChunkStore>();
builder.Services.AddSingleton<IndexService>();
builder.Services.AddHealthChecks().AddOllamaHealthCheck();

var app = builder.Build();
app.MapDefaultEndpoints();

// The index holds text of every case; only backend services (which enforce per-case access first) may query it.
var api = app.MapGroup("/api/index").RequireAuthorization(ServiceAuthPolicies.Internal);

api.MapPost("/documents", async (IndexDocumentRequest request, IndexService service, CancellationToken ct) =>
        Results.Ok(await service.IndexDocumentAsync(request, ct)))
    .WithName("IndexDocument")
    .WithSummary("Chunks, embeds and stores a document's pages (replacing any previous version).");

api.MapPost("/search", async (SearchRequest request, IndexService service, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(request.Query)
            ? Results.Problem("Query is required", statusCode: StatusCodes.Status400BadRequest)
            : Results.Ok(await service.SearchAsync(request, ct)))
    .WithName("Search")
    .WithSummary("Hybrid BM25 + vector search within a case.");

api.MapGet("/cases/{caseId:guid}/chunks", async (Guid caseId, Guid? documentId, IndexService service, CancellationToken ct) =>
        Results.Ok(await service.GetChunksAsync(caseId, documentId, ct)))
    .WithName("GetChunks");

api.MapDelete("/cases/{caseId:guid}/documents/{documentId:guid}", async (Guid caseId, Guid documentId, IndexService service, CancellationToken ct) =>
    {
        await service.DeleteDocumentAsync(caseId, documentId, ct);
        return Results.NoContent();
    })
    .WithName("DeleteDocumentFromIndex");

api.MapDelete("/cases/{caseId:guid}", async (Guid caseId, IndexService service, CancellationToken ct) =>
    {
        await service.DeleteCaseAsync(caseId, ct);
        return Results.NoContent();
    })
    .WithName("DeleteCaseFromIndex");

app.Run();

public partial class Program;
