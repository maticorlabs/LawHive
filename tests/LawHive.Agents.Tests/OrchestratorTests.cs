using LawHive.Agents.Api.Agents;
using LawHive.Agents.Api.Clients;
using LawHive.Agents.Api.Orchestration;
using LawHive.Agents.Api.Rules;
using LawHive.Agents.Api.Verification;
using LawHive.Contracts;
using LawHive.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace LawHive.Agents.Tests;

public class OrchestratorTests
{
    private static readonly Guid CaseId = Guid.NewGuid();
    private static readonly Guid DocId = Guid.NewGuid();
    private static readonly CaseDto Matter = new(CaseId, "Rao v. Singh", "Asha Rao", "Rent arrears", null, DateTimeOffset.UtcNow, 2);

    private static readonly IReadOnlyList<PageText> LeasePages =
    [
        new(1, "LEASE AGREEMENT made on 1 January 2024 between Asha Rao (Landlord) and Vikram Singh (Tenant).", 1.0),
        new(2, "The Tenant shall pay monthly rent of $2,400 on or before the 5th day of each month. Contact: asha@rao.in", 1.0)
    ];

    private static readonly SearchHit[] Hits =
    [
        new("c1", DocId, "lease.pdf", 2, "The Tenant shall pay monthly rent of $2,400 on or before the 5th day of each month.", 1, 1, 1, 1),
        new("c2", DocId, "notice.pdf", 1, "Notice served by Asha Rao on 05/03/2024 demanding arrears of $7,200 from Vikram Singh.", 0.9, 1, 1, 1)
    ];

    private static LegalOrchestrator Create(ILlmClient llm, IIndexClient? index = null, IDocumentsClient? docs = null)
    {
        var options = Opts.Create();
        return new LegalOrchestrator(
            new ClassifierAgent(llm, options),
            new FactExtractionAgent(llm, options, NullLogger<FactExtractionAgent>.Instance),
            new RuleBasedExtractor(options),
            new GroundingVerifier(options),
            new RetrievalAgent(llm, index ?? new FakeIndex(Hits), options, NullLogger<RetrievalAgent>.Instance),
            new CaseAnalystAgent(llm, options),
            new AnswerAgent(llm, options),
            new DraftingAgent(llm, options),
            docs ?? new FakeDocuments(Matter),
            options,
            NullLogger<LegalOrchestrator>.Instance);
    }

    [Fact]
    public async Task Intake_KeepsGroundedFactsRejectsHallucinationsAndAddsRuleFacts()
    {
        var llm = new FakeLlm(r =>
            FakeLlm.IsAgent(r, "intake clerk")
                ? """{"documentType":"Lease / Tenancy","documentDate":"1 January 2024","parties":["Asha Rao (Landlord)","Vikram Singh (Tenant)"],"summary":"Residential lease.","language":"English"}"""
                : """
                  {"facts":[
                    {"kind":"Party","label":"Tenant","value":"Vikram Singh","evidence":"between Asha Rao (Landlord) and Vikram Singh (Tenant)","page":1,"date":null},
                    {"kind":"Obligation","label":"Monthly rent","value":"$2,400 by the 5th","evidence":"The Tenant shall pay monthly rent of $2,400 on or before the 5th day of each month","page":2,"date":null},
                    {"kind":"Obligation","label":"Security deposit","value":"$10,000","evidence":"The Tenant paid a security deposit of $10,000","page":2,"date":null}
                  ]}
                  """);

        var result = await Create(llm).IntakeAsync(new IntakeRequest(CaseId, DocId, "lease.pdf", LeasePages), default);

        Assert.Equal("Lease / Tenancy", result.Profile.DocumentType);
        Assert.Contains(result.Facts, f => f.Kind == FactKind.Party && f.Value == "Vikram Singh");
        Assert.Contains(result.Facts, f => f.Label == "Monthly rent");
        Assert.DoesNotContain(result.Facts, f => f.Value.Contains("10,000"));                          // hallucination rejected
        Assert.Contains(result.Facts, f => f.Kind == FactKind.Date && f.NormalizedValue == "2024-01-01"); // rule fact
        Assert.Contains(result.Facts, f => f.Kind == FactKind.Contact && f.Value == "asha@rao.in");
        Assert.Contains(result.Trace, t => t.Agent == "GroundingVerifier" && t.Note!.Contains("1 rejected"));
    }

    [Fact]
    public async Task Intake_DegradesGracefullyWhenModelUnavailable()
    {
        var llm = new FakeLlm(_ => throw new LlmUnavailableException("Ollama down", []));
        var result = await Create(llm).IntakeAsync(new IntakeRequest(CaseId, DocId, "lease.pdf", LeasePages), default);

        Assert.Equal("Unclassified", result.Profile.DocumentType);
        Assert.Contains(result.Facts, f => f.Kind == FactKind.Amount && f.NormalizedValue == "USD 2400.00");
        Assert.Contains(result.Trace, t => t.Agent == ClassifierAgent.Name && t.Status == "failed");
    }

    [Fact]
    public async Task Draft_RevisesUnsupportedValuesAndSavesDraft()
    {
        var drafts = 0;
        var llm = new FakeLlm(r =>
        {
            if (FakeLlm.IsAgent(r, "plan document searches")) return """{"queries":["rent arrears notice","monthly rent clause"]}""";
            if (FakeLlm.IsAgent(r, "revising a legal draft"))
                return "# Letter of Demand\nArrears of $7,200 were demanded by notice served on 5 March 2024 [S2].\nThe monthly rent is $2,400 [S1].\nPlease pay to [[MISSING: bank details]].";
            drafts++;
            return "# Letter of Demand\nArrears of $9,600 were demanded by notice served on 5 March 2024 [S2].\nThe monthly rent is $2,400 [S1].";
        });
        var docs = new FakeDocuments(Matter);
        var index = new FakeIndex(Hits);

        var draft = await Create(llm, index, docs).DraftAsync(new DraftRequest(CaseId, "demand-letter", "Demand the arrears within 14 days."), default);

        Assert.Equal(1, drafts);
        Assert.Contains("$7,200", draft.Content);
        Assert.DoesNotContain(draft.Verification.Issues, i => i.Severity == "High");
        Assert.StartsWith("**Date:** ", draft.Content);                       // generated letter header, not model-written
        Assert.Contains("bank details", draft.Placeholders);
        Assert.Contains("recipient (the opposing party)", draft.Placeholders); // no party facts in this fixture → explicit gap
        Assert.Equal("demand-letter", draft.DraftType);
        Assert.Equal(2, draft.Sources.Count);
        Assert.Contains(draft.Trace, t => t.Agent == "Drafter.Revise");
        Assert.Single(docs.Saved);
        Assert.True(index.Requests.Count >= 3, "original task plus planned queries should be searched");
    }

    [Fact]
    public async Task Ask_ReturnsCitedAnswerWithVerification()
    {
        var llm = new FakeLlm(r => FakeLlm.IsAgent(r, "plan document searches")
            ? """{"queries":[]}"""
            : "The notice was served by Asha Rao on 5 March 2024 [S2], demanding $7,200 [S2].");

        var answer = await Create(llm).AskAsync(new AskRequest(CaseId, "Who served notice and when?"), default);

        Assert.Contains("Asha Rao", answer.Answer);
        Assert.Equal(1.0, answer.Verification.GroundingScore);
        Assert.Equal(2, answer.Sources.Count);
    }

    [Fact]
    public async Task Analyze_BuildsTimelineFromFactsAndVerifiesCitations()
    {
        var facts = new[]
        {
            new ExtractedFact(FactKind.Date, "Date", "1 January 2024", "Lease made on 1 January 2024.", DocId, 1, 1, "rule", "2024-01-01", "lease.pdf"),
            new ExtractedFact(FactKind.Event, "Notice served", "Notice demanding arrears", "Notice served by Asha Rao on 05/03/2024", DocId, 1, 0.9, "llm", "2024-03-05", "notice.pdf")
        };
        var llm = new FakeLlm(r => FakeLlm.IsAgent(r, "plan document searches")
            ? """{"queries":["arrears"]}"""
            : """{"summary":"Asha Rao claims arrears of $7,200 from Vikram Singh [S2].","keyIssues":["Whether rent of $2,400 was paid [S1]."],"strengths":[],"risks":["Arrears figure of $8,000 [S2]."],"missingInformation":["Rent ledger"]}""");

        var analysis = await Create(llm, docs: new FakeDocuments(Matter, facts)).AnalyzeAsync(new CaseAnalysisRequest(CaseId, null), default);

        Assert.Equal(["2024-01-01", "2024-03-05"], analysis.Timeline.Select(t => t.NormalizedDate));
        Assert.Contains(analysis.Verification.Issues, i => i.Severity == "High" && i.Problem.Contains("8000"));
        Assert.Equal(["Rent ledger"], analysis.MissingInformation);
    }

    [Fact]
    public async Task Ask_AttachesCitationsTheModelOmittedOnlyWhereSupported()
    {
        var llm = new FakeLlm(r => FakeLlm.IsAgent(r, "plan document searches")
            ? """{"queries":[]}"""
            : "Asha Rao served notice on 5 March 2024 demanding arrears of $7,200 from Vikram Singh. The tenant also owes a $500 cleaning fee.");

        var answer = await Create(llm).AskAsync(new AskRequest(CaseId, "What did the notice demand?"), default);

        Assert.Contains("from Vikram Singh [S2].", answer.Answer);
        Assert.Contains("$500 cleaning fee.", answer.Answer);                      // unsupported → left uncited
        Assert.Single(answer.Verification.Issues, i => i.Problem.Contains("no source citation"));
        Assert.Contains(answer.Trace, t => t.Agent == "CitationLinker" && t.Note!.StartsWith("attached 1 "));
    }

    [Fact]
    public async Task CitedFactsAreReturnedAsClickableReferencesWithEvidence()
    {
        var facts = new[]
        {
            new ExtractedFact(FactKind.Party, "Tenant", "Vikram Singh", "between Asha Rao (Landlord) and Vikram Singh (Tenant)", DocId, 1, 0.9, "llm", null, "lease.pdf"),
            new ExtractedFact(FactKind.Contact, "Email address", "asha@rao.in", "Contact: asha@rao.in", DocId, 2, 0.98, "rule", "asha@rao.in", "lease.pdf")
        };
        var llm = new FakeLlm(r => FakeLlm.IsAgent(r, "plan document searches") ? """{"queries":[]}""" : "The tenant is Vikram Singh [F1].");

        var answer = await Create(llm, docs: new FakeDocuments(Matter, facts)).AskAsync(new AskRequest(CaseId, "Who is the tenant?"), default);

        var fact = Assert.Single(answer.Sources, s => s.Tag.StartsWith('F'));
        Assert.Equal("F1", fact.Tag);
        Assert.Equal("lease.pdf", fact.DocumentName);
        Assert.Contains("Evidence: \"between Asha Rao (Landlord) and Vikram Singh (Tenant)\"", fact.Excerpt);
        Assert.Equal(2, answer.Sources.Count(s => s.Tag.StartsWith('S')));
    }

    [Fact]
    public async Task UnknownCaseThrowsNotFound()
    {
        var llm = new FakeLlm(_ => "{}");
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            Create(llm, docs: new FakeDocuments(null)).AskAsync(new AskRequest(CaseId, "q"), default));
    }

    [Fact]
    public void RetrievalFusionRewardsChunksFoundByMultipleQueries()
    {
        var a = new SearchHit("a", DocId, "x.pdf", 1, "A", 1, 0, 0, 1);
        var b = new SearchHit("b", DocId, "x.pdf", 2, "B", 1, 0, 0, 1);
        var sources = RetrievalAgent.Fuse([new SearchResponse([a, b], "hybrid", 0), new SearchResponse([b], "hybrid", 0)], 1);
        Assert.Equal("b", Assert.Single(sources).ChunkId);
        Assert.Equal("S1", sources[0].Tag);
    }

    [Fact]
    public void BetterPrefersFewerHighIssuesThenHigherScore()
    {
        var high = new VerificationReport(2, 2, 1, 1, [new VerificationIssue("High", "s", "p")], 0.5);
        var clean = new VerificationReport(2, 2, 2, 0, [], 1.0);
        Assert.True(LegalOrchestrator.Better(clean, high));
        Assert.False(LegalOrchestrator.Better(high, clean));
    }
}
