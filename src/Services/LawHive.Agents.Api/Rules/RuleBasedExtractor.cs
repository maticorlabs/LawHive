using System.Globalization;
using System.Text.RegularExpressions;
using LawHive.Contracts;
using Microsoft.Extensions.Options;

namespace LawHive.Agents.Api.Rules;

/// <summary>
/// Deterministic extraction of high-precision facts — dates, money, case numbers / citations, statutes and
/// contact details — with the exact surrounding sentence as evidence. Runs in milliseconds and never hallucinates;
/// the LLM agents add semantic facts on top.
/// </summary>
public sealed partial class RuleBasedExtractor(IOptions<AgentsOptions> options)
{
    [GeneratedRegex(@"(?<cur>[$£€₹]|\bRs\.?|\bINR|\bUSD|\bGBP|\bEUR|\bUS\$)\s?(?<num>\d{1,3}(?:[,\s]\d{2,3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)(?:\s?(?<mult>million|billion|lakhs?|crores?|k)\b)?(?:/-)?", RegexOptions.IgnoreCase)]
    private static partial Regex CurrencyPrefixed();

    [GeneratedRegex(@"\b(?<num>\d{1,3}(?:,\d{2,3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)\s?(?<mult>million|billion|lakhs?|crores?)?\s?(?<cur>dollars|pounds(?:\s+sterling)?|euros|rupees)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CurrencySuffixed();

    [GeneratedRegex(@"\b(?:Case|Claim|Suit|Appeal|Petition|Docket|Index|File|Matter|Complaint|Application|Writ|Reference|Ref)\s*(?:No\.?|Number|#)\s*[:.]?\s*(?<id>[A-Z0-9][A-Za-z0-9\-/:.()]*\d[A-Za-z0-9\-/:()]*(?:\s+of\s+(?:1[89]|20)\d{2})?)", RegexOptions.IgnoreCase)]
    private static partial Regex LabelledCaseNumber();

    [GeneratedRegex(@"\b\d{1,2}:\d{2}-[a-z]{2,3}-\d{3,6}(?:-[A-Z]{2,4})*\b", RegexOptions.IgnoreCase)]
    private static partial Regex UsFederalDocket();

    [GeneratedRegex(@"\[(?:1[89]|20)\d{2}\]\s+(?:UKSC|UKHL|UKPC|EWCA\s+(?:Civ|Crim)|EWHC|EWFC|UKUT|UKFTT|CSIH|CSOH|NICA|IESC|HCA|SGCA|[A-Z]{2,6})\s+\d+(?:\s+\([A-Za-z ]+\))?")]
    private static partial Regex NeutralCitation();

    [GeneratedRegex(@"\bAIR\s+(?:1[89]|20)\d{2}\s+[A-Z][A-Za-z]*\s+\d+\b|\((?:1[89]|20)\d{2}\)\s+\d+\s+SCC\s+\d+\b")]
    private static partial Regex IndianCitation();

    [GeneratedRegex(@"\b\d{1,4}\s+(?:U\.\s?S\.|S\.\s?Ct\.|L\.\s?Ed\.(?:\s?2d)?|F\.(?:\s?2d|\s?3d|\s?4th)?|F\.\s?Supp\.(?:\s?2d|\s?3d)?|N\.E\.(?:2d|3d)?|N\.W\.(?:2d)?|S\.W\.(?:2d|3d)?|P\.(?:2d|3d)?|A\.(?:2d|3d)?|So\.(?:\s?2d|\s?3d)?)\s+\d{1,5}\b")]
    private static partial Regex UsReporterCitation();

    [GeneratedRegex(@"\b\d+\s+U\.\s?S\.\s?C\.(?:\s?A\.)?\s*§+\s*\d+[a-z]*(?:\([a-z0-9]+\))*|\b(?:Section|Sec\.|§{1,2})\s*\d+[A-Z]?(?:\(\w+\))*(?:\s+(?:of\s+the\s+)?(?:[A-Z][A-Za-z.]*\s+){1,7}(?:Act|Code|Rules|Regulations|Ordinance|Constitution)(?:,?\s+(?:1[89]|20)\d{2})?)?|\bArticle\s+\d+[A-Z]?(?:\(\d+\))?\s+of\s+the\s+(?:[A-Z][A-Za-z]*\s?){1,5}")]
    private static partial Regex Statute();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b(?:Tel|Telephone|Phone|Ph|Mobile|Mob|Cell|Fax)\.?\s*(?:No\.?)?\s*[:\-]?\s*(?<num>\+?[\d][\d\s().\-]{7,18}\d)", RegexOptions.IgnoreCase)]
    private static partial Regex Phone();

    public IReadOnlyList<ExtractedFact> Extract(Guid documentId, string documentName, IReadOnlyList<PageText> pages)
    {
        var facts = new List<ExtractedFact>();
        var order = options.Value.DateOrder;
        foreach (var page in pages)
        {
            var text = page.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var confidence = Math.Round(0.98 * Math.Clamp(page.Confidence, 0, 1), 3);

            ExtractedFact Fact(FactKind kind, string label, string value, int index, int length, string? normalized = null) =>
                new(kind, label, value.Trim(), Evidence(text, index, length), documentId, page.PageNumber, confidence, "rule", normalized, documentName);

            foreach (var d in DateNormalizer.FindAll(text, order))
            {
                facts.Add(Fact(FactKind.Date, d.Ambiguous ? $"Date (ambiguous, read as {order})" : "Date", d.Raw, d.Index, d.Length, d.Normalized));
            }
            foreach (Match m in CurrencyPrefixed().Matches(text))
            {
                facts.Add(Fact(FactKind.Amount, "Monetary amount", m.Value, m.Index, m.Length, NormalizeAmount(m.Groups["cur"].Value, m.Groups["num"].Value, m.Groups["mult"].Value)));
            }
            foreach (Match m in CurrencySuffixed().Matches(text))
            {
                facts.Add(Fact(FactKind.Amount, "Monetary amount", m.Value, m.Index, m.Length, NormalizeAmount(m.Groups["cur"].Value, m.Groups["num"].Value, m.Groups["mult"].Value)));
            }
            foreach (Match m in LabelledCaseNumber().Matches(text))
            {
                var id = m.Groups["id"].Value.TrimEnd('.', ',', ')', ':');
                facts.Add(Fact(FactKind.CaseNumber, "Case / reference number", id, m.Index, m.Length, id.ToUpperInvariant()));
            }
            foreach (var regex in new[] { UsFederalDocket(), NeutralCitation(), IndianCitation(), UsReporterCitation() })
            {
                foreach (Match m in regex.Matches(text))
                {

                    var label = regex == UsFederalDocket() ? "Court docket number" : "Case law citation";
                    facts.Add(Fact(FactKind.CaseNumber, label, m.Value, m.Index, m.Length, CollapseSpaces(m.Value)));
                }
            }
            foreach (Match m in Statute().Matches(text))
            {
                facts.Add(Fact(FactKind.Statute, "Statutory reference", m.Value, m.Index, m.Length, CollapseSpaces(m.Value)));
            }
            foreach (Match m in Email().Matches(text))
            {
                facts.Add(Fact(FactKind.Contact, "Email address", m.Value, m.Index, m.Length, m.Value.ToLowerInvariant()));
            }
            foreach (Match m in Phone().Matches(text))
            {
                var digits = new string(m.Groups["num"].Value.Where(c => char.IsDigit(c) || c == '+').ToArray());
                if (digits.Count(char.IsDigit) >= 8) facts.Add(Fact(FactKind.Contact, "Phone / fax number", m.Groups["num"].Value, m.Index, m.Length, digits));
            }
        }
        return facts;
    }

    internal static string? NormalizeAmount(string currency, string number, string multiplier)
    {
        var code = currency.Trim().TrimEnd('.').ToUpperInvariant() switch
        {
            "$" or "USD" or "US$" or "DOLLARS" => "USD",
            "£" or "GBP" or "POUNDS" or "POUNDS STERLING" => "GBP",
            "€" or "EUR" or "EUROS" => "EUR",
            "₹" or "RS" or "INR" or "RUPEES" => "INR",
            var other => other
        };
        var clean = number.Replace(",", "").Replace(" ", "");
        if (!decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)) return null;
        value *= multiplier.ToLowerInvariant() switch
        {
            "k" => 1_000m,
            "million" => 1_000_000m,
            "billion" => 1_000_000_000m,
            "lakh" or "lakhs" => 100_000m,
            "crore" or "crores" => 10_000_000m,
            _ => 1m
        };
        return $"{code} {value.ToString("0.00", CultureInfo.InvariantCulture)}";
    }

    /// <summary>The sentence (bounded to ~300 chars) surrounding a match — the verbatim proof for the fact.</summary>
    internal static string Evidence(string text, int index, int length)
    {
        const int window = 150;
        var start = Math.Max(0, index - window);
        var end = Math.Min(text.Length, index + length + window);

        var sentenceStart = FindSentenceStart(text, index, start);
        if (sentenceStart >= 0) start = sentenceStart;
        var sentenceEnd = text.IndexOfAny(['\n', ';'], Math.Min(text.Length - 1, index + length));
        var period = FindSentenceEnd(text, index + length);
        if (period >= 0 && (sentenceEnd < 0 || period < sentenceEnd)) sentenceEnd = period;
        if (sentenceEnd >= 0 && sentenceEnd < end) end = sentenceEnd + 1;

        return CollapseSpaces(text[start..end]).Trim();
    }

    /// <summary>Start of the sentence containing <paramref name="index"/>: after a line break, ';' or a terminal
    /// punctuation mark followed by whitespace — so dots inside emails, URLs, "U.S.C." or "5.00" don't cut the quote.</summary>
    private static int FindSentenceStart(string text, int index, int lowerBound)
    {
        for (var i = index - 1; i >= lowerBound; i--)
        {
            var c = text[i];
            if (c is '\n' or ';') return i + 1;
            if (c is '.' or '!' or '?' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])) return i + 1;
        }
        return -1;
    }

    private static int FindSentenceEnd(string text, int from)
    {
        for (var i = from; i < text.Length - 1; i++)
        {
            if (text[i] is '.' or '!' or '?' && char.IsWhiteSpace(text[i + 1]) && i + 2 < text.Length && char.IsUpper(text[i + 2]))
            {
                return i;
            }
        }
        return -1;
    }

    private static string CollapseSpaces(string s) => WhitespaceRun().Replace(s, " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();
}
