using System.Text.RegularExpressions;
using LawHive.Agents.Api.Rules;
using LawHive.Contracts;

namespace LawHive.Agents.Api.Verification;

/// <summary>
/// Deterministic critic for generated analyses and drafts. Each statement is checked against the sources it
/// cites: citations must exist, every number/date must appear in the cited text, and proper names should too.
/// Factual statements with no citation at all are flagged. Produces the grounding score shown to the lawyer.
/// </summary>
public static partial class CitationVerifier
{
    [GeneratedRegex(@"\[((?:[SF]\d+)(?:\s*[,;]\s*[SF]?\d+)*)\]")]
    private static partial Regex CitationGroup();

    [GeneratedRegex(@"[SF]?\d+")]
    private static partial Regex CitationTag();

    [GeneratedRegex(@"\[\[MISSING:\s*([^\]]+)\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex MissingPlaceholder();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z""(\[])")]
    private static partial Regex SentenceSplit();

    [GeneratedRegex(@"\b[A-Z][a-zA-Z'\-]{2,}\b")]
    private static partial Regex CapitalisedWord();

    private static readonly HashSet<string> CommonCapitalised = new(StringComparer.OrdinalIgnoreCase)
    {
        "The", "This", "That", "These", "Those", "There", "Their", "They", "We", "Our", "You", "Your", "Its", "His", "Her", "And", "But",
        "For", "With", "From", "Under", "Upon", "Any", "All", "Each", "Such", "Further", "However", "Accordingly", "Therefore", "Pursuant",
        "Plaintiff", "Plaintiffs", "Defendant", "Defendants", "Claimant", "Respondent", "Petitioner", "Appellant", "Applicant", "Court",
        "Agreement", "Contract", "Section", "Article", "Clause", "Act", "Code", "Client", "Party", "Parties", "Dear", "Sir", "Madam",
        "Notice", "Letter", "Subject", "Esq", "Ltd", "Inc", "LLC", "LLP", "Company", "Tenant", "Landlord", "Lessor", "Lessee", "Buyer",
        "Seller", "Vendor", "Purchaser", "Employer", "Employee", "Mr", "Mrs", "Ms", "Dr", "Hon", "Honourable", "Honorable", "Justice",
        "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December",
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "Yours", "Sincerely", "Faithfully", "Regards",
        "Please", "Kindly", "Note", "Date", "Dated", "Re", "Without", "Prejudice", "Payment", "Demand", "Summary", "Facts", "Background",
        "Issues", "Analysis", "Conclusion", "Recommendation", "Recommendations", "Risk", "Risks", "Evidence", "Exhibit", "Schedule",
        "Annexure", "Appendix", "Page", "Document", "Documents", "Order", "Judgment", "Tribunal", "State", "Government", "If", "In", "On",
        "At", "As", "By", "To", "Of", "It", "He", "She", "Not", "No", "Yes", "Both", "Either", "Neither", "When", "Where", "Which", "While",
        // Defined terms that contracts capitalise but that are not names.
        "Lease", "Deed", "Tenancy", "Licence", "License", "Premises", "Property", "Rent", "Deposit", "Interest", "Default", "Breach",
        "Termination", "Repair", "Repairs", "Maintenance", "Term", "Effective", "Owner", "Occupier", "Guarantor", "Borrower", "Lender"
    };

    /// <param name="Paragraph">The line/paragraph the sentence came from — context for checks that span sentences.</param>
    public sealed record Statement(string Text, IReadOnlyList<string> Tags, string Paragraph);

    public static VerificationReport Verify(string content, IReadOnlyDictionary<string, string> sources, string dateOrder = "DMY")
    {
        var issues = new List<VerificationIssue>();
        int total = 0, cited = 0, verified = 0, unsupported = 0, uncitedFactual = 0;
        var sourceTexts = sources.Values.ToList();
        var corpus = string.Join("\n\n", sourceTexts);

        foreach (var statement in Statements(content))
        {
            total++;
            var claim = Clean(statement.Text);
            var clauseIssue = CheckClauseReferences(claim, Clean(statement.Paragraph), sourceTexts);
            if (clauseIssue is not null) issues.Add(clauseIssue with { Sentence = Shorten(statement.Text) });

            if (statement.Tags.Count == 0)
            {
                if (IsFactual(claim) || HasClauseReference(claim))
                {
                    uncitedFactual++;
                    issues.Add(new VerificationIssue("Medium", Shorten(statement.Text), "Factual statement has no source citation"));
                }
                continue;
            }

            cited++;
            var missingTags = statement.Tags.Where(t => !sources.ContainsKey(t)).ToList();
            if (missingTags.Count > 0)
            {
                unsupported++;
                issues.Add(new VerificationIssue("High", Shorten(statement.Text), $"Cites non-existent source(s): {string.Join(", ", missingTags)}"));
                continue;
            }

            var support = string.Join("\n", statement.Tags.Select(t => sources[t]));
            var problems = CheckSupport(claim, support, dateOrder, out var severity);
            if (clauseIssue?.Severity == "High")
            {
                unsupported++;
                if (problems is not null) issues.Add(new VerificationIssue(severity, Shorten(statement.Text), problems));
            }
            else if (problems is null)
            {
                verified++;
            }
            else
            {
                if (severity == "High") unsupported++;
                else verified++;
                issues.Add(new VerificationIssue(severity, Shorten(statement.Text), problems));
            }
        }

        // Placeholders must say what is missing; wrapping a value that is in the documents hides a known fact.
        foreach (var placeholder in Placeholders(content))
        {
            if (placeholder.Length >= 3 && corpus.Contains(placeholder, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new VerificationIssue("Low", $"[[MISSING: {placeholder}]]",
                    $"\"{placeholder}\" appears in the documents — use the value, or describe what is actually missing"));
            }
        }

        // Score = verified citations over all statements that needed one. Text with no factual claims has nothing to refute.
        var denominator = cited + uncitedFactual;
        var score = denominator == 0 ? 1.0 : Math.Round((double)verified / denominator, 3);
        return new VerificationReport(total, cited, verified, unsupported, issues, score);
    }

    [GeneratedRegex(@"\b(?<kind>clause|cl\.|section|sec\.|article|art\.|paragraph|para\.?)\s*(?<num>\d{1,3}(?:\.\d{1,3})?[A-Za-z]?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseReference();

    private static readonly HashSet<string> GenericLegalWords = new(StringComparer.Ordinal)
    {
        "clause", "section", "article", "paragraph", "para", "lease", "agreement", "contract", "tenant", "landlord", "party",
        "parties", "terms", "term", "per", "breach", "breached", "obligation", "obligated", "pursuant", "accordance", "provision",
        "provided", "letter", "notice", "document", "documents", "therefore", "hereby", "dated", "under", "said"
    };

    internal static bool HasClauseReference(string text) => ClauseReference().IsMatch(text);

    /// <summary>
    /// "Clause N" must point at a clause whose text concerns what is being said. A clause found by its numbered heading
    /// (e.g. "7. GOVERNING LAW ...") that shares no meaningful word stem with the surrounding paragraph is reported as a
    /// mis-citation. The paragraph is used as context because the link is often made in the next sentence.
    /// </summary>
    internal static VerificationIssue? CheckClauseReferences(string claim, string paragraph, IReadOnlyCollection<string> sourceTexts)
    {
        foreach (Match m in ClauseReference().Matches(claim))
        {
            var number = m.Groups["num"].Value;
            var label = $"{m.Groups["kind"].Value} {number}";
            var bodies = sourceTexts.SelectMany(t => FindClauseBodies(t, number)).ToList();
            if (bodies.Count == 0)
            {
                var literal = new Regex($@"\b(?:clause|section|article|paragraph|para\.?)\s*{Regex.Escape(number)}\b", RegexOptions.IgnoreCase);
                if (!sourceTexts.Any(literal.IsMatch))
                {
                    return new VerificationIssue("Medium", claim, $"{label} not found in the retrieved sources — confirm it exists and says this");
                }
                continue;
            }

            var contextWords = MeaningfulWords(ClauseReference().Replace(string.IsNullOrWhiteSpace(paragraph) ? claim : paragraph, " "));
            if (contextWords.Count < 2) continue;
            // Several documents may number their paragraphs; only flag when no candidate clause relates to the text.
            if (bodies.All(b => !SharesStem(contextWords, TextMatching.ContentWords(b))))
            {
                var heading = bodies[0].Length > 70 ? bodies[0][..67] + "..." : bodies[0];
                return new VerificationIssue("High", claim, $"{label} reads \"{heading.Trim()}\" — it does not concern this statement");
            }
        }
        return null;
    }

    /// <summary>True when every clause referenced in <paramref name="claim"/> is present in <paramref name="source"/> and relevant.</summary>
    internal static bool ClauseReferencesSupportedBy(string claim, string paragraph, string source) =>
        HasClauseReference(claim) &&
        ClauseReference().Matches(claim).All(m => FindClauseBodies(source, m.Groups["num"].Value).Any()) &&
        CheckClauseReferences(claim, paragraph, [source]) is null;

    private static HashSet<string> MeaningfulWords(string text) =>
        TextMatching.ContentWords(text).Where(w => !GenericLegalWords.Contains(w) && !w.All(char.IsDigit)).ToHashSet();

    /// <summary>Exact word match, or a shared stem of 6+ letters ("termination" ~ "terminate", "repairs" ~ "repair").</summary>
    internal static bool SharesStem(IReadOnlyCollection<string> words, IEnumerable<string> other)
    {
        var otherSet = other.ToHashSet();
        if (words.Any(otherSet.Contains)) return true;
        var stems = otherSet.Where(w => w.Length >= 6).Select(w => w[..6]).ToHashSet();
        return words.Any(w => w.Length >= 6 && stems.Contains(w[..6]));
    }

    /// <summary>Texts of numbered clauses ("5. LATE PAYMENT. Rent unpaid ...") up to the next numbered clause.</summary>
    internal static IEnumerable<string> FindClauseBodies(string text, string number)
    {
        var heading = new Regex($@"(?m)^[ \t]*(?:clause\s+)?{Regex.Escape(number)}[.)]\s+(?<body>.+?)(?=^[ \t]*\d{{1,3}}[.)]\s|\n[ \t]*\n|\z)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return heading.Matches(text).Select(match => match.Groups["body"].Value.Trim()).Where(b => b.Length > 0);
    }

    /// <summary>Returns null when supported; otherwise a description and severity.</summary>
    internal static string? CheckSupport(string claim, string support, string dateOrder, out string severity)
    {
        severity = "Low";
        var problems = new List<string>();

        // Dates: compare normalised values so "5 March 2023" matches "05/03/2023".
        var supportDates = DateNormalizer.FindAll(support, dateOrder).Select(d => d.Normalized).ToHashSet();
        var claimDates = DateNormalizer.FindAll(claim, dateOrder);
        var claimWithoutDates = claim;
        foreach (var d in claimDates.OrderByDescending(d => d.Index))
        {
            if (!supportDates.Contains(d.Normalized) && !support.Contains(d.Raw, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"date \"{d.Raw}\" not in cited source");
            }
            claimWithoutDates = claimWithoutDates.Remove(d.Index, d.Length);
        }

        var supportNumbers = TextMatching.Numbers(support);
        foreach (var n in TextMatching.Numbers(claimWithoutDates))
        {
            if (n.Length > 1 && !supportNumbers.Contains(n)) problems.Add($"number \"{n}\" not in cited source");
        }

        if (problems.Count > 0)
        {
            severity = "High";
            return string.Join("; ", problems);
        }

        var normalizedSupport = TextMatching.Normalize(support);
        var names = CapitalisedWord().Matches(claim)
            .Select(m => m.Value)
            .Where(w => !CommonCapitalised.Contains(w))
            .Distinct()
            .Where(w => !normalizedSupport.Contains(w.ToLowerInvariant(), StringComparison.Ordinal))
            .ToList();
        if (names.Count > 0)
        {
            severity = "Medium";
            return $"name(s) {string.Join(", ", names.Select(n => $"\"{n}\""))} not found in cited source";
        }

        var words = TextMatching.ContentWords(claim);
        if (words.Count >= 6)
        {
            var supportWords = TextMatching.ContentWords(support).ToHashSet();
            var overlap = words.Count(w => supportWords.Contains(w)) / (double)words.Count;
            if (overlap < 0.2)
            {
                severity = "Low";
                return $"weak overlap with cited source ({overlap:P0}) — check the citation is the right one";
            }
        }
        return null;
    }

    public static IEnumerable<Statement> Statements(string content)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("---") || line.StartsWith('|')) continue;
            line = line.TrimStart('-', '*', '•', ' ', '>');
            line = NumberedPrefix().Replace(line, "");
            foreach (var sentence in SentenceSplit().Split(line))
            {
                var s = sentence.Trim();
                if (s.Length < 12) continue;
                var tags = CitationGroup().Matches(s)
                    .SelectMany(m => ExpandTags(m.Groups[1].Value))
                    .Distinct()
                    .ToList();
                var bare = Clean(s);
                if (WordCount(bare) < 4 && tags.Count == 0) continue;
                if (IsBoilerplate(bare) && tags.Count == 0) continue;
                yield return new Statement(s, tags, line);
            }
        }
    }

    [GeneratedRegex(@"^\(?\d+[.)]\s+|^\(?[a-z][.)]\s+|^[ivx]+[.)]\s+")]
    private static partial Regex NumberedPrefix();

    private static IEnumerable<string> ExpandTags(string group)
    {
        var prefix = 'S';
        foreach (Match m in CitationTag().Matches(group))
        {
            var v = m.Value;
            if (char.IsLetter(v[0])) prefix = v[0];
            else v = prefix + v;
            yield return v;
        }
    }

    /// <summary>All citation tags used anywhere in <paramref name="content"/>, e.g. {"S1", "F4"}.</summary>
    public static IReadOnlySet<string> CitedTags(string content) =>
        CitationGroup().Matches(content).SelectMany(m => ExpandTags(m.Groups[1].Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> Placeholders(string content) =>
        MissingPlaceholder().Matches(content).Select(m => m.Groups[1].Value.Trim()).Distinct().ToList();

    internal static string Clean(string s) => MissingPlaceholder().Replace(CitationGroup().Replace(s, ""), "").Trim();

    internal static bool IsFactual(string claim) =>
        TextMatching.Numbers(claim).Any(n => n.Length > 1) ||
        DateNormalizer.FindAll(claim).Count > 0 ||
        CapitalisedWord().Matches(claim).Skip(1).Any(m => !CommonCapitalised.Contains(m.Value));

    private static readonly string[] Boilerplate =
    [
        "dear", "yours", "sincerely", "regards", "faithfully", "kind regards", "without prejudice", "private and confidential",
        "please do not hesitate", "we look forward", "thank you"
    ];

    internal static bool IsBoilerplate(string s) =>
        Boilerplate.Any(b => s.StartsWith(b, StringComparison.OrdinalIgnoreCase));

    private static int WordCount(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static string Shorten(string s) => s.Length > 220 ? s[..217] + "..." : s;
}
