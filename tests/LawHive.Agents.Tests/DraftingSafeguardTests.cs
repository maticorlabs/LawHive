using LawHive.Agents.Api.Agents;
using LawHive.Agents.Api.Drafting;
using LawHive.Agents.Api.Verification;
using LawHive.Contracts;

namespace LawHive.Agents.Tests;

public class DraftCleanerTests
{
    [Fact]
    public void RemovesALoopedSecondCopyOfTheLetter()
    {
        // Shape of the real qwen2.5:3b output: the whole letter re-emitted, header lines merged without blank lines.
        const string looped =
            "## Background\nThe tenant has not paid rent for April and May 2024.\n\n## Demand\nPay Rs. 90,000 within 14 days.\n\n" +
            "Date: June 14, 2024\nRecipient: Vikram Singh\n## Background\nThe tenant has not paid rent for April and May 2024.\n\n## Demand\nPay Rs. 90,000 within 14 days.";

        var (text, removed) = DraftCleaner.RemoveRepetition(looped);

        Assert.Equal(4, removed);
        Assert.Single(text.Split('\n'), l => l == "## Demand");
        Assert.Single(text.Split('\n'), l => l.StartsWith("Pay Rs. 90,000"));
    }

    [Fact]
    public void KeepsTableRowsAndShortLines()
    {
        const string text = "| Date | Event |\n|---|---|\n| 2024 | x |\n| 2024 | x |\nOK\nOK";
        Assert.Equal(0, DraftCleaner.RemoveRepetition(text).Removed);
    }

    [Fact]
    public void StripsHeaderLinesTheModelWroteAnyway()
    {
        var body = DraftCleaner.StripModelHeader("[Firm letterhead placeholder]\nDate: June 14, 2024\n**To:** Vikram Singh\nAddress: 14 Lake View Road\nSubject: Demand\n\nDear Mr Singh,\nRent is due.");
        Assert.StartsWith("Dear Mr Singh,", body);
    }
}

public class LetterHeaderBuilderTests
{
    private static readonly Guid Doc = Guid.NewGuid();
    private static readonly CaseDto Matter = new(Guid.NewGuid(), "Rao v. Singh", "Asha Rao", "Rent arrears", null, DateTimeOffset.UtcNow, 3);

    private static CaseContext Context(params ExtractedFact[] facts) => new()
    {
        Case = Matter,
        Facts = facts.Select((f, i) => ($"F{i + 1}", f)).ToList(),
        Sources = [],
        Documents = []
    };

    private static ExtractedFact Party(string name, string role) =>
        new(FactKind.Party, role, name, $"{name} (the \"{role}\")", Doc, 1, 0.9, "llm", null, "lease.txt");

    private static readonly ExtractedFact LandlordAddress = new(FactKind.Address, "Landlord's address", "14 Lake View Road, Bengaluru 560001",
        "between Asha Rao, residing at 14 Lake View Road, Bengaluru 560001 (the \"Landlord\"), and Vikram Singh (the \"Tenant\")", Doc, 1, 0.9, "llm", null, "lease.txt");

    private static readonly DraftTemplate Demand = DraftTemplates.Resolve("demand-letter");

    [Fact]
    public void AddressesTheCounterpartyAndNeverBorrowsAnotherPartysAddress()
    {
        var header = LetterHeaderBuilder.Build(Demand, Context(Party("Asha Rao", "Landlord"), Party("Vikram Singh", "Tenant"), LandlordAddress),
            new DateTimeOffset(2026, 11, 14, 10, 0, 0, TimeSpan.Zero));

        Assert.Contains("**Date:** 14 November 2026", header);
        Assert.Contains("**To:** Vikram Singh [F2]", header);
        Assert.Contains("[[MISSING: postal address of Vikram Singh]]", header);   // the landlord's address is not used
        Assert.DoesNotContain("Lake View", header);
        Assert.Contains("**Re:** Rao v. Singh", header);
    }

    [Fact]
    public void UsesAnAddressWhoseEvidenceBelongsToTheRecipient()
    {
        var tenantAddress = new ExtractedFact(FactKind.Address, "Tenant's address", "Unit 7B, Palm Residency, Bengaluru",
            "Vikram Singh, residing at Unit 7B, Palm Residency, Bengaluru", Doc, 1, 0.9, "llm", null, "notice.txt");
        var header = LetterHeaderBuilder.Build(Demand, Context(Party("Vikram Singh", "Tenant"), LandlordAddress, tenantAddress), DateTimeOffset.Now);
        Assert.Contains("**Address:** Unit 7B, Palm Residency, Bengaluru [F3]", header);
    }

    [Theory]
    [InlineData("Vikram Singh, residing at Unit 7B, Palm Residency", "Unit 7B, Palm Residency", true)]
    [InlineData("Vikram Singh (Tenant), of Unit 7B, Palm Residency", "Unit 7B, Palm Residency", true)]
    [InlineData("between Asha Rao, residing at 14 Lake View Road, and Vikram Singh", "14 Lake View Road", false)]
    [InlineData("Vikram Singh and Asha Rao, residing at 14 Lake View Road", "14 Lake View Road", false)]
    public void AddressMustAttachDirectlyToTheName(string evidence, string address, bool expected)
    {
        Assert.Equal(expected, LetterHeaderBuilder.AddressBelongsTo(evidence, "Vikram Singh", address));
    }

    [Fact]
    public void AmbiguousRecipientBecomesAPlaceholderAndWitnessesAreIgnored()
    {
        var header = LetterHeaderBuilder.Build(Demand,
            Context(Party("Vikram Singh", "Tenant"), Party("Rohan Das", "Guarantor"), Party("Meera Iyer", "Witness")), DateTimeOffset.Now);
        Assert.Contains("[[MISSING: recipient — one of Vikram Singh, Rohan Das]]", header);
        Assert.DoesNotContain("Meera", header);
    }

    [Fact]
    public void ClientAdviceIsAddressedToTheClient()
    {
        var header = LetterHeaderBuilder.Build(DraftTemplates.Resolve("client-advice"), Context(Party("Vikram Singh", "Tenant")), DateTimeOffset.Now);
        Assert.Contains("**To:** Asha Rao", header);
    }
}

public class ClauseReferenceTests
{
    private static readonly Dictionary<string, string> Sources = new()
    {
        ["S1"] = "lease-agreement.txt\n5. LATE PAYMENT. Rent unpaid for more than 15 days after the due date attracts interest at 18% per annum.\n" +
                 "6. TERMINATION. Either party may terminate this Lease by giving two (2) months' written notice.\n" +
                 "7. GOVERNING LAW. This Lease is governed by the Karnataka Rent Act, 1999, and the courts at Bengaluru shall have exclusive jurisdiction.",
        ["S2"] = "notice.txt\n1. That the addressee occupies the flat.\n2. That rent is unpaid."
    };

    [Fact]
    public void FlagsAClauseThatDoesNotSayWhatTheDraftClaims()
    {
        // The real draft blamed the leaking ceiling on "clause 7", which is the governing-law clause.
        var report = CitationVerifier.Verify("The leaking ceiling has not been repaired as required by clause 7 of the lease [S1].", Sources);
        var issue = Assert.Single(report.Issues, i => i.Severity == "High");
        Assert.Contains("clause 7 reads \"GOVERNING LAW.", issue.Problem);
        Assert.Equal(1, report.UnsupportedCitations);
    }

    // Verbatim paragraph from the second real qwen2.5:3b draft.
    private const string FurtherActionParagraph =
        "In the event of your failure to comply with the above demand by the deadline, I will be compelled to take further action " +
        "as provided for under clause 6 of the Lease Agreement. This includes considering termination of the lease and pursuing " +
        "any other remedies available under the law.";

    [Fact]
    public void ClauseLinkMadeInTheNextSentenceIsNotAMisCitation()
    {
        var report = CitationVerifier.Verify(FurtherActionParagraph, Sources);
        Assert.DoesNotContain(report.Issues, i => i.Severity == "High");
        Assert.Contains(report.Issues, i => i.Problem.Contains("no source citation")); // still asks for a citation
    }

    [Fact]
    public void LinkerCitesTheSourceThatContainsAReferencedClause()
    {
        var linked = CitationLinker.Link(FurtherActionParagraph, Sources);

        Assert.Equal(1, linked.Attached);
        Assert.Contains("under clause 6 of the Lease Agreement [S1].", linked.Content);
        var report = CitationVerifier.Verify(linked.Content, Sources);
        Assert.DoesNotContain(report.Issues, i => i.Severity is "High" or "Medium");
    }

    [Fact]
    public void LinkerDoesNotCiteAnIrrelevantClause()
    {
        var linked = CitationLinker.Link("The leaking ceiling must be repaired by the landlord under clause 7 of the lease.", Sources);
        Assert.Equal(0, linked.Attached);
    }

    [Theory]
    [InlineData("termination", "terminate", true)]
    [InlineData("repairs", "repair", true)]
    [InlineData("governing", "government", true)]
    [InlineData("ceiling", "courts", false)]
    public void StemMatching(string a, string b, bool expected)
    {
        Assert.Equal(expected, CitationVerifier.SharesStem([a], [b]));
    }

    [Fact]
    public void AcceptsARelevantClause()
    {
        var report = CitationVerifier.Verify("Interest at 18% per annum applies to rent unpaid for more than 15 days under clause 5 [S1].", Sources);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void OtherDocumentsNumberedParagraphsDoNotCauseFalseAlarms()
    {
        // "clause 2" matches both the lease? (no) and the notice's paragraph 2, which is about unpaid rent → related.
        var report = CitationVerifier.Verify("Under clause 2 the rent remains unpaid [S2].", Sources);
        Assert.DoesNotContain(report.Issues, i => i.Severity == "High");
    }

    [Fact]
    public void ReportsClausesThatDoNotExist()
    {
        var report = CitationVerifier.Verify("Repairs are the landlord's duty under clause 12 [S1].", Sources);
        Assert.Contains(report.Issues, i => i.Severity == "Medium" && i.Problem.Contains("clause 12 not found"));
    }

    [Fact]
    public void FlagsPlaceholdersWrappingKnownValues()
    {
        var report = CitationVerifier.Verify("Signed: [[MISSING: Karnataka Rent Act]]", Sources);
        Assert.Contains(report.Issues, i => i.Severity == "Low" && i.Problem.Contains("appears in the documents"));
    }
}
