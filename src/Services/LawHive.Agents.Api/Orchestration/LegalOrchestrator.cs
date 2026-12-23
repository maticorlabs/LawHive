using LawHive.Agents.Api.Agents;
using LawHive.Agents.Api.Clients;
using LawHive.Agents.Api.Drafting;
using LawHive.Agents.Api.Rules;
using LawHive.Agents.Api.Verification;
using LawHive.Contracts;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Api.Orchestration;

/// <summary>
/// Coordinates the agent team. Independent agents run concurrently; generative output always passes through a
/// deterministic verifier, and drafts with high-severity problems go back to the drafter for one repair round.
/// </summary>
public sealed class LegalOrchestrator(
    ClassifierAgent classifier,
    FactExtractionAgent factExtractor,
    RuleBasedExtractor rules,
    GroundingVerifier grounding,
    RetrievalAgent retriever,
    CaseAnalystAgent analyst,
    AnswerAgent answerer,
    DraftingAgent drafter,
    IDocumentsClient documents,
    IOptions<AgentsOptions> options,
    ILogger<LegalOrchestrator> logger)
{
    private readonly AgentsOptions _options = options.Value;

    // ---------------------------------------------------------------- Intake (per document)

    public async Task<IntakeResponse> IntakeAsync(IntakeRequest request, CancellationToken ct)
    {
        var traces = new List<AgentTrace>();

        var ruleWatch = System.Diagnostics.Stopwatch.StartNew();
        var ruleFacts = rules.Extract(request.DocumentId, request.DocumentName, request.Pages);
        traces.Add(new AgentTrace("RuleExtractor", "deterministic", ruleWatch.ElapsedMilliseconds, "ok", $"{ruleFacts.Count} facts"));

        var classifyTask = Guard(() => classifier.RunAsync(request, ct), ClassifierAgent.Name);
        var extractTask = Guard(() => factExtractor.RunAsync(request, ct), FactExtractionAgent.Name);
        await Task.WhenAll(classifyTask, extractTask);

        var (profileResult, classifyTrace) = classifyTask.Result;
        var (llmFacts, extractTrace) = extractTask.Result;
        traces.Add(classifyTrace);
        traces.Add(extractTrace);

        var profile = profileResult ?? ClassifierAgent.Fallback(request, ruleFacts);

        var groundWatch = System.Diagnostics.Stopwatch.StartNew();
        var (kept, rejected) = grounding.Filter(llmFacts ?? [], request.Pages);
        traces.Add(new AgentTrace("GroundingVerifier", "deterministic", groundWatch.ElapsedMilliseconds, "ok",
            $"{kept.Count} grounded, {rejected} rejected as unsupported"));

        var merged = FactMerger.Merge(ruleFacts.Concat(kept));
        logger.LogInformation("Intake {Document}: {Type}; {Facts} facts ({Rule} rule, {Llm} llm kept, {Rejected} rejected)",
            request.DocumentName, profile.DocumentType, merged.Count, ruleFacts.Count, kept.Count, rejected);
        return new IntakeResponse(profile, merged, traces);
    }

    // ---------------------------------------------------------------- Case analysis

    public async Task<CaseAnalysis> AnalyzeAsync(CaseAnalysisRequest request, CancellationToken ct)
    {
        var task = string.IsNullOrWhiteSpace(request.Focus)
            ? "Overall assessment: parties, chronology, claims, defences, obligations, breaches, deadlines, amounts in dispute."
            : request.Focus!;
        var (context, traces, allFacts) = await BuildContextAsync(request.CaseId, task, null, ct);
        var timeline = TimelineBuilder.Build(allFacts);

        var (analysis, trace) = await analyst.RunAsync(context, request.Focus, ct);
        traces.Add(trace);

        var support = context.SupportTexts();
        var linked = 0;
        string Link(string text)
        {
            var result = CitationLinker.Link(text, support, _options.DateOrder);
            linked += result.Attached;
            return result.Content;
        }
        var summary = Link(analysis.Summary ?? "");
        var keyIssues = (analysis.KeyIssues ?? []).Select(Link).ToList();
        var strengths = (analysis.Strengths ?? []).Select(Link).ToList();
        var risks = (analysis.Risks ?? []).Select(Link).ToList();

        var generated = string.Join("\n", new[] { summary }.Concat(keyIssues).Concat(strengths).Concat(risks));
        var verification = CitationVerifier.Verify(generated, support, _options.DateOrder);
        traces.Add(new AgentTrace("CitationVerifier", "deterministic", 0, "ok",
            $"grounding {verification.GroundingScore:P0}" + (linked > 0 ? $"; {linked} omitted citation(s) attached by the linker" : "")));

        return new CaseAnalysis(
            request.CaseId,
            summary,
            keyIssues,
            timeline,
            strengths,
            risks,
            analysis.MissingInformation ?? [],
            context.CitableReferences(generated),
            verification,
            traces);
    }

    // ---------------------------------------------------------------- Q&A

    public async Task<AskResponse> AskAsync(AskRequest request, CancellationToken ct)
    {
        var (context, traces, _) = await BuildContextAsync(request.CaseId, request.Question, request.DocumentIds, ct);
        var (raw, trace) = await answerer.RunAsync(context, request.Question, ct);
        traces.Add(trace);
        var support = context.SupportTexts();
        var answer = LinkCitations(DraftCleaner.RemoveRepetition(raw).Text, support, traces);
        var verification = CitationVerifier.Verify(answer, support, _options.DateOrder);
        return new AskResponse(answer, context.CitableReferences(answer), verification, traces);
    }

    // ---------------------------------------------------------------- Drafting

    public async Task<DraftResponse> DraftAsync(DraftRequest request, CancellationToken ct)
    {
        var template = DraftTemplates.Resolve(request.DraftType);
        var researchTask = $"{template.Title}: {request.Instructions}. Find: {template.SearchFocus}.";
        var (context, traces, _) = await BuildContextAsync(request.CaseId, researchTask, request.DocumentIds, ct);
        var support = context.SupportTexts();

        var (rawDraft, draftTrace) = await drafter.DraftAsync(context, template, request, ct);
        traces.Add(draftTrace);
        var draft = PrepareDraftBody(rawDraft, template, support, traces);
        var report = CitationVerifier.Verify(draft, support, _options.DateOrder);
        traces.Add(new AgentTrace("CitationVerifier", "deterministic", 0, "ok",
            $"{report.VerifiedCitations}/{report.CitedStatements} cited statements verified, {report.Issues.Count} issue(s)"));

        for (var round = 0; round < _options.MaxRepairRounds && report.Issues.Any(i => i.Severity == "High"); round++)
        {
            try
            {
                var (rawRevision, reviseTrace) = await drafter.ReviseAsync(context, draft, report, ct);
                traces.Add(reviseTrace);
                var revised = PrepareDraftBody(rawRevision, template, support, traces);
                var revisedReport = CitationVerifier.Verify(revised, support, _options.DateOrder);
                traces.Add(new AgentTrace("CitationVerifier", "deterministic", 0, "ok",
                    $"after revision: grounding {revisedReport.GroundingScore:P0} (was {report.GroundingScore:P0})"));
                if (Better(revisedReport, report))
                {
                    (draft, report) = (revised, revisedReport);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Draft revision failed; keeping first draft");
                traces.Add(new AgentTrace(DraftingAgent.Name + ".Revise", "-", 0, "failed", ex.Message));
            }
        }

        // Letters get a header built from verified facts (date, recipient, address, reference) — never model-guessed.
        // The verification report covers the generated body; header values are traceable by construction.
        var content = template.IsLetter
            ? LetterHeaderBuilder.Build(template, context, DateTimeOffset.Now) + "\n\n" + draft
            : draft;

        var response = new DraftResponse(
            Guid.NewGuid(),
            request.CaseId,
            template.Key,
            context.Case is null ? template.Title : $"{template.Title} — {context.Case.Title}",
            content,
            context.CitableReferences(content),
            CitationVerifier.Placeholders(content),
            report,
            traces,
            DateTimeOffset.UtcNow);

        try
        {
            await documents.SaveDraftAsync(response, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Draft generated but could not be saved to the Documents service");
        }
        return response;
    }

    /// <summary>Removes looped/repeated output and any header the model wrote anyway, then attaches supported citations.</summary>
    private string PrepareDraftBody(string raw, DraftTemplate template, IReadOnlyDictionary<string, string> support, List<AgentTrace> traces)
    {
        var (text, removed) = DraftCleaner.RemoveRepetition(raw);
        if (template.IsLetter) text = DraftCleaner.StripModelHeader(text);
        if (removed > 0)
        {
            traces.Add(new AgentTrace("DraftCleaner", "deterministic", 0, "ok", $"removed {removed} repeated line(s) the model looped on"));
        }
        return LinkCitations(text, support, traces);
    }

    private string LinkCitations(string text, IReadOnlyDictionary<string, string> support, List<AgentTrace> traces)
    {
        var result = CitationLinker.Link(text, support, _options.DateOrder);
        if (result.Attached > 0)
        {
            traces.Add(new AgentTrace("CitationLinker", "deterministic", 0, "ok",
                $"attached {result.Attached} citation(s) the model omitted — only where the cited text contains every number, date and name"));
        }
        return result.Content;
    }

    internal static bool Better(VerificationReport candidate, VerificationReport current)
    {
        var candidateHigh = candidate.Issues.Count(i => i.Severity == "High");
        var currentHigh = current.Issues.Count(i => i.Severity == "High");
        return candidateHigh < currentHigh || (candidateHigh == currentHigh && candidate.GroundingScore > current.GroundingScore);
    }

    // ---------------------------------------------------------------- Shared context

    private async Task<(CaseContext Context, List<AgentTrace> Traces, IReadOnlyList<ExtractedFact> AllFacts)> BuildContextAsync(
        Guid caseId, string task, IReadOnlyList<Guid>? documentIds, CancellationToken ct)
    {
        var caseTask = documents.GetCaseAsync(caseId, ct);
        var factsTask = documents.GetCaseFactsAsync(caseId, ct);
        await Task.WhenAll(caseTask, factsTask);
        var matter = caseTask.Result;
        if (matter is null) throw new KeyNotFoundException($"Case {caseId} not found");
        var facts = factsTask.Result;

        var (sources, retrievalTrace) = await retriever.RetrieveAsync(caseId, task, $"{matter.Title} ({matter.MatterType})", documentIds, ct);

        var context = new CaseContext
        {
            Case = matter,
            Facts = CaseContext.SelectFacts(facts.Facts, _options.MaxFacts, documentIds),
            Sources = sources,
            Documents = facts.Documents
        };
        return (context, [retrievalTrace], facts.Facts);
    }

    private async Task<(T? Result, AgentTrace Trace)> Guard<T>(Func<Task<(T, AgentTrace)>> run, string agent) where T : class
    {
        try
        {
            var (result, trace) = await run();
            return (result, trace);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Agent {Agent} failed", agent);
            return (null, new AgentTrace(agent, "-", 0, "failed", ex.Message));
        }
    }
}
