using LawHive.Agents.Api;
using LawHive.Agents.Api.Agents;
using LawHive.Agents.Api.Clients;
using LawHive.Agents.Api.Drafting;
using LawHive.Agents.Api.Orchestration;
using LawHive.Agents.Api.Rules;
using LawHive.Agents.Api.Verification;
using LawHive.Contracts;
using LawHive.Llm;
using LawHive.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("agents");

builder.Services.Configure<AgentsOptions>(builder.Configuration.GetSection(AgentsOptions.Section));
builder.Services.AddLawHiveLlm(builder.Configuration);

builder.Services.AddServiceClient<IIndexClient, IndexClient>(e => e.Index, TimeSpan.FromSeconds(60));
builder.Services.AddServiceClient<IDocumentsClient, DocumentsClient>(e => e.Documents, TimeSpan.FromSeconds(30));

builder.Services.AddSingleton<RuleBasedExtractor>();
builder.Services.AddSingleton<GroundingVerifier>();
builder.Services.AddSingleton<ClassifierAgent>();
builder.Services.AddSingleton<FactExtractionAgent>();
builder.Services.AddScoped<RetrievalAgent>();
builder.Services.AddSingleton<CaseAnalystAgent>();
builder.Services.AddSingleton<AnswerAgent>();
builder.Services.AddSingleton<DraftingAgent>();
builder.Services.AddScoped<LegalOrchestrator>();

builder.Services.AddHealthChecks().AddOllamaHealthCheck(LawHive.Llm.ModelTier.Fast, LawHive.Llm.ModelTier.Reasoning);

var app = builder.Build();
app.MapDefaultEndpoints();

var api = app.MapGroup("/api/agents");

api.MapPost("/intake", async (IntakeRequest request, LegalOrchestrator orchestrator, CancellationToken ct) =>
        Results.Ok(await orchestrator.IntakeAsync(request, ct)))
    .RequireAuthorization(ServiceAuthPolicies.Internal) // called by the Documents pipeline, never by browsers
    .WithName("Intake")
    .WithSummary("Classifies a document and extracts verified facts (rules + LLM + grounding check).");

api.MapPost("/analyze", async (CaseAnalysisRequest request, LegalOrchestrator orchestrator, CancellationToken ct) =>
        await Handle(() => orchestrator.AnalyzeAsync(request, ct)))
    .WithName("AnalyzeCase")
    .WithSummary("Cited case assessment: summary, issues, chronology, strengths, risks and gaps.");

api.MapPost("/ask", async (AskRequest request, LegalOrchestrator orchestrator, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(request.Question)
            ? Results.Problem("Question is required", statusCode: 400)
            : await Handle(() => orchestrator.AskAsync(request, ct)))
    .WithName("Ask")
    .WithSummary("Answers a question about the case strictly from its documents, with citations.");

api.MapPost("/draft", async (DraftRequest request, LegalOrchestrator orchestrator, CancellationToken ct) =>
        await Handle(() => orchestrator.DraftAsync(request, ct)))
    .WithName("Draft")
    .WithSummary("Researches, drafts, verifies and (if needed) revises a legal document.");

api.MapGet("/templates", () => Results.Ok(DraftTemplates.Describe()))
    .WithName("DraftTemplates");

app.Run();

static async Task<IResult> Handle<T>(Func<Task<T>> action)
{
    try
    {
        return Results.Ok(await action());
    }
    catch (KeyNotFoundException ex)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
    }
    catch (LlmUnavailableException ex)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Language model unavailable");
    }
}

public partial class Program;
