using LawHive.Agents.Api.Agents;
using LawHive.Agents.Api.Rules;
using LawHive.Agents.Api.Verification;
using LawHive.Contracts;

namespace LawHive.Agents.Tests;

public class DateNormalizerTests
{
    [Theory]
    [InlineData("signed on 5 March 2023", "2023-03-05")]
    [InlineData("dated March 5th, 2023", "2023-03-05")]
    [InlineData("this 5th day of March, A.D. 1923", "1923-03-05")]
    [InlineData("on the 12th day of Sept. in the year 1911", "1911-09-12")]
    [InlineData("effective 2024-01-31", "2024-01-31")]
    [InlineData("served 25/12/2023", "2023-12-25")]
    public void NormalisesCommonAndArchaicForms(string text, string expected)
    {
        Assert.Equal(expected, Assert.Single(DateNormalizer.FindAll(text)).Normalized);
    }

    [Fact]
    public void AmbiguousNumericDatesFollowConfiguredOrder()
    {
        var dmy = Assert.Single(DateNormalizer.FindAll("04/05/2023", "DMY"));
        var mdy = Assert.Single(DateNormalizer.FindAll("04/05/2023", "MDY"));
        Assert.Equal("2023-05-04", dmy.Normalized);
        Assert.Equal("2023-04-05", mdy.Normalized);
        Assert.True(dmy.Ambiguous);
    }

    [Fact]
    public void RejectsImpossibleDates()
    {
        Assert.Empty(DateNormalizer.FindAll("31/02/2020"));
        Assert.Empty(DateNormalizer.FindAll("30 February 2021"));
    }

    [Fact]
    public void TryNormalizeHandlesFreeText()
    {
        Assert.Equal("2024-06-30", DateNormalizer.TryNormalize("on or before 30 June 2024"));
        Assert.Null(DateNormalizer.TryNormalize("next Tuesday"));
    }
}

public class RuleBasedExtractorTests
{
    private static readonly Guid Doc = Guid.NewGuid();

    private static IReadOnlyList<ExtractedFact> Extract(string text, double confidence = 1.0) =>
        new RuleBasedExtractor(Opts.Create()).Extract(Doc, "doc.pdf", [new PageText(4, text, confidence)]);

    [Theory]
    [InlineData("The balance of $1,250.50 remains unpaid.", "USD 1250.50")]
    [InlineData("A deposit of £5,000 was paid.", "GBP 5000.00")]
    [InlineData("Compensation of Rs. 5,00,000/- is claimed.", "INR 500000.00")]
    [InlineData("damages of ₹3 crore were sought", "INR 30000000.00")]
    [InlineData("a sum of 2.5 million dollars", "USD 2500000.00")]
    [InlineData("fees of EUR 750 apply", "EUR 750.00")]
    public void ExtractsAndNormalisesAmounts(string text, string normalized)
    {
        var amount = Extract(text).First(f => f.Kind == FactKind.Amount);
        Assert.Equal(normalized, amount.NormalizedValue);
        Assert.Equal("rule", amount.Source);
        Assert.Equal(4, amount.PageNumber);
    }

    [Theory]
    [InlineData("In re Case No. 2:23-cv-01234-JLR pending before the court", "2:23-cv-01234-JLR")]
    [InlineData("See Civil Appeal No. 4512 of 2019 decided earlier", "4512 of 2019")]
    [InlineData("as held in [2019] UKSC 5 by the court", "[2019] UKSC 5")]
    [InlineData("relying on AIR 1973 SC 1461 the bench", "AIR 1973 SC 1461")]
    [InlineData("following 410 U.S. 113 the court", "410 U.S. 113")]
    public void ExtractsCaseNumbersAndCitations(string text, string expected)
    {
        Assert.Contains(Extract(text), f => f.Kind == FactKind.CaseNumber && f.Value.Contains(expected));
    }

    [Theory]
    [InlineData("an offence under Section 420 of the Indian Penal Code was alleged", "Section 420 of the Indian Penal Code")]
    [InlineData("a claim under 42 U.S.C. § 1983 for damages", "42 U.S.C. § 1983")]
    [InlineData("violates Article 21 of the Constitution of India", "Article 21 of the Constitution")]
    public void ExtractsStatutes(string text, string expected)
    {
        Assert.Contains(Extract(text), f => f.Kind == FactKind.Statute && f.Value.Contains(expected));
    }

    [Fact]
    public void ExtractsContactsWithEvidenceSentence()
    {
        var facts = Extract("Our office is closed. Contact the agent at agent@realty.co.uk or Tel: +44 20 7946 0958 for keys. Thank you.");
        Assert.Contains(facts, f => f.Kind == FactKind.Contact && f.NormalizedValue == "agent@realty.co.uk");
        var phone = facts.Single(f => f.Label.StartsWith("Phone"));
        Assert.Equal("+442079460958", phone.NormalizedValue);
        Assert.StartsWith("Contact the agent", phone.Evidence);
        Assert.DoesNotContain("Thank you", phone.Evidence);
    }

    [Fact]
    public void ScalesConfidenceByOcrQuality()
    {
        var fact = Extract("Paid $100 today.", confidence: 0.7).First(f => f.Kind == FactKind.Amount);
        Assert.Equal(0.686, fact.Confidence, 3);
    }
}

public class TextMatchingTests
{
    [Fact]
    public void WindowCoverageToleratesOcrNoise()
    {
        var page = "Whereas the Lessee has failed to pay the rent due on 1st April 2024, the Lessor hereby gives notice.";
        Assert.Equal(1.0, TextMatching.WindowCoverage("the Lessee has failed to pay the rent", page));
        Assert.True(TextMatching.WindowCoverage("the Lessee has fa1led to pay the rent", page) >= 0.8);
        Assert.True(TextMatching.WindowCoverage("the Lessor agreed to waive all arrears", page) < 0.6);
    }

    [Fact]
    public void NumbersNormaliseFormatting()
    {
        Assert.Equal(new HashSet<string> { "5000", "12.5" }, TextMatching.Numbers("5,000 and 12.50 and 5000.00"));
    }
}

public class GroundingVerifierTests
{
    private static readonly IReadOnlyList<PageText> Pages =
    [
        new(1, "LEASE AGREEMENT between Asha Rao (Landlord) and Vikram Singh (Tenant).", 1.0),
        new(2, "The Tenant shall pay monthly rent of $2,400 on or before the 5th day of each month.", 0.9)
    ];

    private static ExtractedFact Fact(string value, string evidence, int page) =>
        new(FactKind.Obligation, "Monthly rent", value, evidence, Guid.Empty, page, 0.9, "llm");

    private readonly GroundingVerifier _verifier = new(Opts.Create());

    [Fact]
    public void AcceptsVerbatimEvidence()
    {
        Assert.True(_verifier.Verify(Fact("$2,400 per month", "The Tenant shall pay monthly rent of $2,400", 2), Pages).Grounded);
    }

    [Fact]
    public void ReanchorsWrongPage()
    {
        var result = _verifier.Verify(Fact("$2,400", "shall pay monthly rent of $2,400", 1), Pages);
        Assert.True(result.Grounded);
        Assert.Equal(2, result.PageNumber);
    }

    [Fact]
    public void RejectsFabricatedEvidence()
    {
        var result = _verifier.Verify(Fact("$3,000", "The Tenant agreed to a rent increase to $3,000", 2), Pages);
        Assert.False(result.Grounded);
    }

    [Fact]
    public void RejectsValueNumbersMissingFromEvidence()
    {
        var result = _verifier.Verify(Fact("$2,800", "The Tenant shall pay monthly rent of $2,400", 2), Pages);
        Assert.False(result.Grounded);
        Assert.Contains("2800", result.Reason);
    }

    [Fact]
    public void FilterScalesConfidenceByOcrQuality()
    {
        var (kept, rejected) = _verifier.Filter([Fact("$2,400", "The Tenant shall pay monthly rent of $2,400", 2), Fact("x", "invented quote here", 1)], Pages);
        Assert.Equal(1, rejected);
        Assert.Equal(0.81, Assert.Single(kept).Confidence, 2);
    }
}

public class CitationVerifierTests
{
    private static readonly Dictionary<string, string> Sources = new()
    {
        ["S1"] = "lease.pdf\nThe Tenant shall pay monthly rent of $2,400. The lease commenced on 1 January 2024.",
        ["S2"] = "notice.pdf\nNotice served by Asha Rao on 05/03/2024 demanding arrears of $7,200.",
        ["F1"] = "Party: Vikram Singh\nVikram Singh (Tenant)\nlease.pdf"
    };

    [Fact]
    public void VerifiesSupportedStatements()
    {
        var report = CitationVerifier.Verify("The monthly rent is $2,400 [S1]. Vikram Singh is the tenant [F1].", Sources);
        Assert.Equal(2, report.CitedStatements);
        Assert.Equal(2, report.VerifiedCitations);
        Assert.Empty(report.Issues);
        Assert.Equal(1.0, report.GroundingScore);
    }

    [Fact]
    public void MatchesDatesAcrossFormats()
    {
        var report = CitationVerifier.Verify("Asha Rao served notice on 5 March 2024 [S2].", Sources);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void FlagsWrongNumbersAsHigh()
    {
        var report = CitationVerifier.Verify("Arrears of $9,000 were demanded [S2].", Sources);
        var issue = Assert.Single(report.Issues);
        Assert.Equal("High", issue.Severity);
        Assert.Contains("9000", issue.Problem);
        Assert.Equal(1, report.UnsupportedCitations);
    }

    [Fact]
    public void FlagsNonExistentCitation()
    {
        var report = CitationVerifier.Verify("The deposit was $500 [S9].", Sources);
        Assert.Contains("non-existent", Assert.Single(report.Issues).Problem);
    }

    [Fact]
    public void FlagsUncitedFactualStatements()
    {
        var report = CitationVerifier.Verify("The tenant paid $1,000 on 2 February 2024 to Mr Kapoor.", Sources);
        Assert.Equal("Medium", Assert.Single(report.Issues).Severity);
        Assert.Equal(0, report.GroundingScore);
    }

    [Fact]
    public void FlagsUnknownNamesAsMedium()
    {
        var report = CitationVerifier.Verify("The lease was signed by Rahul Mehta on 1 January 2024 [S1].", Sources);
        var issue = Assert.Single(report.Issues);
        Assert.Equal("Medium", issue.Severity);
        Assert.Contains("Rahul", issue.Problem);
    }

    [Fact]
    public void ExpandsGroupedCitationsAndSkipsHeadingsAndBoilerplate()
    {
        var statements = CitationVerifier.Statements("# Background\nDear Sir,\nRent of $2,400 and arrears of $7,200 are due [S1, S2].\nYours faithfully,").ToList();
        var statement = Assert.Single(statements);
        Assert.Equal(["S1", "S2"], statement.Tags);
    }

    [Fact]
    public void ExtractsMissingPlaceholders()
    {
        Assert.Equal(["tenant's address", "signatory"], CitationVerifier.Placeholders("To [[MISSING: tenant's address]] ... [[MISSING: signatory]] [[missing: signatory]]"));
    }
}

public class FactPipelineTests
{
    [Fact]
    public void BatchSplitsLargePagesButKeepsPageNumbers()
    {
        var big = string.Join("\n\n", Enumerable.Range(1, 40).Select(i => new string('x', 180) + i));
        var batches = FactExtractionAgent.Batch([new PageText(1, "small", 1), new PageText(2, big, 1)], 2000);
        Assert.True(batches.Count >= 4);
        Assert.All(batches.SelectMany(b => b), p => Assert.True(p.Text.Length <= 2000));
        Assert.Equal(2, batches[^1][0].PageNumber);
    }

    [Fact]
    public async Task LlmPassIsCappedForVeryLongDocuments()
    {
        var llm = new FakeLlm(_ => """{"facts":[]}""");
        var agent = new FactExtractionAgent(llm, Opts.Create(o => { o.FactBatchChars = 1000; o.MaxFactBatches = 2; }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FactExtractionAgent>.Instance);
        var pages = Enumerable.Range(1, 6).Select(i => new PageText(i, new string('x', 900), 1)).ToList();

        var (_, trace) = await agent.RunAsync(new IntakeRequest(Guid.Empty, Guid.Empty, "long.pdf", pages), default);

        Assert.Equal(2, llm.Requests.Count);
        Assert.Contains("first 2 of 6 batches (through page 2)", trace.Note);
    }

    [Fact]
    public void ScoreIsNeutralWhenTextMakesNoFactualClaims()
    {
        Assert.Equal(1.0, CitationVerifier.Verify("The documents provided do not establish this.", new Dictionary<string, string>()).GroundingScore);
    }

    [Fact]
    public void MergerPrefersRuleFactsForAmountsAndKeepsDistinctParties()
    {
        var doc = Guid.NewGuid();
        var facts = FactMerger.Merge([
            new ExtractedFact(FactKind.Amount, "Monetary amount", "$2,400", "pay $2,400", doc, 1, 0.98, "rule", "USD 2400.00"),
            new ExtractedFact(FactKind.Amount, "Monthly rent", "$2,400", "pay $2,400", doc, 1, 0.9, "llm", "USD 2400.00"),
            new ExtractedFact(FactKind.Party, "Landlord", "Asha Rao", "Asha Rao (Landlord)", doc, 1, 0.9, "llm"),
            new ExtractedFact(FactKind.Party, "Landlord", "Asha Rao", "Asha Rao (Landlord)", doc, 2, 0.8, "llm"),
            new ExtractedFact(FactKind.Party, "Tenant", "Vikram Singh", "Vikram Singh (Tenant)", doc, 1, 0.9, "llm")
        ]);
        Assert.Equal("rule", Assert.Single(facts, f => f.Kind == FactKind.Amount).Source);
        Assert.Equal(2, facts.Count(f => f.Kind == FactKind.Party));
    }

    [Fact]
    public void TimelineIsSortedAndPrefersDescriptiveEvents()
    {
        var doc = Guid.NewGuid();
        var timeline = TimelineBuilder.Build([
            new ExtractedFact(FactKind.Date, "Date", "5 March 2024", "Notice dated 5 March 2024.", doc, 2, 1, "rule", "2024-03-05", "n.pdf"),
            new ExtractedFact(FactKind.Event, "Notice served", "Landlord served notice to quit", "served notice", doc, 2, 0.9, "llm", "2024-03-05", "n.pdf"),
            new ExtractedFact(FactKind.Date, "Date", "1 January 2024", "Lease commenced on 1 January 2024.", doc, 1, 1, "rule", "2024-01-01", "l.pdf"),
            new ExtractedFact(FactKind.Party, "Tenant", "X", "X", doc, 1, 1, "llm")
        ]);
        Assert.Equal(["2024-01-01", "2024-03-05"], timeline.Select(t => t.NormalizedDate));
        Assert.Contains("Landlord served notice", timeline[1].Event);
    }

    [Fact]
    public void FactSelectionPrioritisesKindsAndDeduplicates()
    {
        var doc = Guid.NewGuid();
        var selected = CaseContext.SelectFacts([
            new ExtractedFact(FactKind.Contact, "Email", "a@b.com", "a@b.com", doc, 1, 1, "rule"),
            new ExtractedFact(FactKind.Party, "Tenant", "Vikram", "Vikram", doc, 1, 0.9, "llm"),
            new ExtractedFact(FactKind.Party, "Tenant", "vikram", "Vikram", doc, 2, 0.8, "llm")
        ], 10, null);
        Assert.Equal(2, selected.Count);
        Assert.Equal(("F1", FactKind.Party), (selected[0].Tag, selected[0].Fact.Kind));
    }
}
