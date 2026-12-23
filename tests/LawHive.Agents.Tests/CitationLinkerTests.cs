using LawHive.Agents.Api.Verification;

namespace LawHive.Agents.Tests;

public class CitationLinkerTests
{
    // Excerpts mirroring the sample case (reminder email + tenant's reply).
    private static readonly Dictionary<string, string> Sources = new()
    {
        ["S3"] = "reminder-email.eml\nThe rent of Rs. 45,000 due on 5 April 2024 and the rent of Rs. 45,000 due on 5 May 2024 remain unpaid. The total outstanding is Rs. 90,000.",
        ["S4"] = "tenant-reply.txt\nI propose to pay Rs. 45,000 on 30 June 2024 and the balance of Rs. 45,000 on 31 July 2024. I request that the late payment interest be waived. Also, the kitchen ceiling has been leaking since 2 May 2024."
    };

    [Fact]
    public void AttachesCitationsToTheUncitedAnswerASmallModelProduced()
    {
        // Verbatim answer from qwen2.5:3b during the end-to-end run: correct facts, no citation tags.
        const string answer =
            "The outstanding rent is Rs. 90,000 for April and May 2024, which the tenant proposes to pay in two installments: " +
            "Rs. 45,000 on 30 June 2024 and the balance of Rs. 45,000 on 31 July 2024. " +
            "The tenant also requests the late payment interest to be waived and the leaking ceiling issue to be addressed.";

        var result = CitationLinker.Link(answer, Sources);

        Assert.Equal(2, result.Attached);
        Assert.Contains("31 July 2024 [S3][S4].", result.Content); // numbers span both documents → both cited
        Assert.EndsWith("to be addressed [S4].", result.Content);
        var report = CitationVerifier.Verify(result.Content, Sources);
        Assert.Empty(report.Issues);
        Assert.Equal(1.0, report.GroundingScore);
    }

    [Fact]
    public void NeverCitesAStatementWhoseNumbersNoSourceContains()
    {
        var result = CitationLinker.Link("The tenant owes Rs. 1,20,000 in total arrears for 2024.", Sources);
        Assert.Equal(0, result.Attached);
        Assert.Contains(CitationVerifier.Verify(result.Content, Sources).Issues, i => i.Problem.Contains("no source citation"));
    }

    [Fact]
    public void LeavesCitedSentencesHeadingsAndPlaceholdersAlone()
    {
        const string text = "# Background\nRent of Rs. 45,000 was due on 5 April 2024 [S3].\nPay to [[MISSING: bank details]].";
        var result = CitationLinker.Link(text, Sources);
        Assert.Equal(0, result.Attached);
        Assert.Equal(text, result.Content);
    }

    [Fact]
    public void KeepsBulletPrefixAndPutsCitationBeforeFullStop()
    {
        var result = CitationLinker.Link("  - Rent of Rs. 45,000 was due on 5 April 2024.", Sources);
        Assert.Equal("  - Rent of Rs. 45,000 was due on 5 April 2024 [S3].", result.Content);
    }

    [Fact]
    public void DoesNotPointGeneralStatementsAtWeaklyRelatedSources()
    {
        var result = CitationLinker.Link("Courts generally expect landlords to act reasonably before terminating any tenancy agreement.", Sources);
        Assert.Equal(0, result.Attached);
    }
}
