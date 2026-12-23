using LawHive.Contracts;

namespace LawHive.Agents.Api.Drafting;

public enum RecipientRule
{
    None,
    Counterparty,
    Client
}

/// <param name="Recipient">For letters, who the generated header addresses. <see cref="RecipientRule.None"/> = not a letter.</param>
public sealed record DraftTemplate(
    string Key,
    string Title,
    string Description,
    string Structure,
    string DefaultTone,
    string SearchFocus,
    RecipientRule Recipient = RecipientRule.None)
{
    public bool IsLetter => Recipient != RecipientRule.None;
}

public static class DraftTemplates
{
    private const string LetterNote =
        "The date, recipient, address and reference lines are generated automatically above your text — do not write them. Start with the salutation.";

    public static IReadOnlyList<DraftTemplate> All { get; } =
    [
        new("case-summary", "Case Summary Memo", "Internal memo: parties, facts, chronology, issues, next steps.",
            """
            # Case Summary Memo
            ## Parties
            ## Background facts (chronological, each sentence cited)
            ## Key documents
            ## Issues
            ## Recommended next steps
            """, "neutral, internal", "parties, background facts, key events, dispute, claims"),

        new("demand-letter", "Letter of Demand", "Formal demand for payment or performance with a deadline.",
            $"""
            {LetterNote}
            Salutation (e.g. "Dear Mr Singh,").
            ## Background — the facts giving rise to the claim, each sentence cited.
            ## The obligation and the breach — quote or closely paraphrase the exact clause or promise, citing it. Refer to a clause by number only if that numbered clause in the sources says so.
            ## Demand — the exact amount or action (cited) and the deadline from the instructions. State any contractual interest rate and its clause; do not calculate interest amounts.
            ## Consequences of non-compliance — only remedies the documents or instructions support.
            Closing ("Yours faithfully,") and a signature line written as [[MISSING: name and designation of signatory]] unless the instructions name the signatory.
            """, "firm, formal, non-threatening", "amount owed, invoices, payment terms, due dates, breach, prior reminders, contract clause",
            RecipientRule.Counterparty),

        new("legal-notice", "Legal Notice", "Statutory or contractual notice served before litigation.",
            $"""
            {LetterNote}
            LEGAL NOTICE, then "Under instructions from and on behalf of our client <client>, we serve the following notice:"
            1. Numbered paragraphs stating the facts in date order, each cited.
            2. The legal or contractual basis relied upon — cite the exact clause; never cite a clause that does not say it.
            3. The specific relief demanded and the time to comply (from the instructions).
            4. Reservation of rights.
            Place and advocate signature block as [[MISSING: advocate name, enrolment number and address]].
            """, "formal", "parties, addresses, agreement clauses, breach, dates, amounts, prior correspondence",
            RecipientRule.Counterparty),

        new("client-advice", "Client Advice Letter", "Plain-English advice to the client on position and options.",
            $"""
            {LetterNote}
            Salutation addressed to the client.
            ## Your situation — the facts as the documents show them, each cited.
            ## The key questions
            ## Our assessment — strengths and risks, each cited.
            ## Your options and our recommendation
            ## What we need from you — the specific missing documents or facts.
            Closing and signature line as [[MISSING: name of advising lawyer]].
            """, "clear, plain English, candid", "client's position, dispute facts, deadlines, risks, amounts",
            RecipientRule.Client),

        new("chronology", "Chronology of Events", "Date-ordered table of events with sources.",
            """
            # Chronology
            | Date | Event | Source |
            |------|-------|--------|
            One row per event in date order; the Source column holds the citation tag(s).
            ## Gaps and inconsistencies in the timeline
            """, "neutral", "dates, events, notices, payments, meetings, deadlines, correspondence"),

        new("contract-review", "Contract Review Memo", "Clause-by-clause review of obligations, risks and red flags.",
            """
            # Contract Review
            ## Parties and term
            ## Key commercial terms (price, payment, deliverables) — cited
            ## Obligations of each party — cited
            ## Termination, liability, indemnity, dispute resolution — cited
            ## Red flags and recommended amendments
            """, "analytical", "parties, term, payment, obligations, termination, liability, indemnity, governing law, dispute resolution"),

        new("motion-outline", "Pleading / Motion Outline", "Skeleton of a pleading or application with facts and grounds.",
            """
            # Court and case number (use [[MISSING: court]] / [[MISSING: case number]] if not in the sources)
            ## Parties
            ## Statement of facts (numbered, each cited)
            ## Grounds / causes of action
            ## Relief sought
            ## Evidence to be annexed (list the documents, with citations)
            """, "formal, court-appropriate", "parties, case number, facts, cause of action, relief, evidence"),

        new("email-reply", "Reply Email", "Professional reply to correspondence in the file.",
            """
            Subject: Re: <subject of the email being answered, copied from the source>
            Greeting.
            Short paragraphs answering the correspondence point by point, each factual sentence cited.
            A clear next step or request.
            Sign-off.
            """, "professional, concise", "latest correspondence, requests made, dates, commitments")
    ];

    public static DraftTemplate Resolve(string? key) =>
        All.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase))
        ?? All.FirstOrDefault(t => string.Equals(t.Title, key, StringComparison.OrdinalIgnoreCase))
        ?? new DraftTemplate(key ?? "custom", string.IsNullOrWhiteSpace(key) ? "Legal Document" : key,
            "Custom draft", "Use a structure appropriate to the requested document, with headings.", "professional", key ?? "");

    public static IReadOnlyList<DraftTemplateDto> Describe() =>
        All.Select(t => new DraftTemplateDto(t.Key, t.Title, t.Description)).ToList();
}
