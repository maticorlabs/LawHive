using System.Globalization;
using System.Text;
using LawHive.Agents.Api.Agents;
using LawHive.Contracts;

namespace LawHive.Agents.Api.Drafting;

/// <summary>
/// Builds a letter's header (date, recipient, address, reference) from verified facts instead of letting a model
/// guess it. Models routinely pick the wrong party's address or copy a date from correspondence; here every value is
/// either traceable to a fact [F#], case metadata, or an explicit [[MISSING: …]] for the lawyer to fill.
/// </summary>
public static partial class LetterHeaderBuilder
{
    public static string Build(DraftTemplate template, CaseContext context, DateTimeOffset today)
    {
        var sb = new StringBuilder();
        sb.Append("**Date:** ").Append(today.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)).Append("  \n");

        var (recipient, recipientTag) = Recipient(template, context);
        sb.Append("**To:** ").Append(recipient).Append(recipientTag is null ? "" : $" [{recipientTag}]").Append("  \n");

        var address = recipient.StartsWith("[[", StringComparison.Ordinal) ? null : FindAddress(recipient, context);
        sb.Append("**Address:** ")
          .Append(address is null ? $"[[MISSING: postal address of {(recipient.StartsWith("[[", StringComparison.Ordinal) ? "the recipient" : recipient)}]]" : $"{address.Value.Fact.Value} [{address.Value.Tag}]")
          .Append("  \n");

        var reference = new StringBuilder(context.Case?.Title ?? template.Title);
        foreach (var (tag, fact) in context.Facts.Where(f => f.Fact.Kind == FactKind.CaseNumber).Take(2))
        {
            reference.Append(" — ").Append(fact.Value).Append(" [").Append(tag).Append(']');
        }
        sb.Append("**Re:** ").Append(reference).Append(" — ").Append(template.Title);
        return sb.ToString();
    }

    /// <summary>People named in documents who are not parties to the dispute.</summary>
    private static readonly string[] NonPartyRoles =
        ["witness", "advocate", "counsel", "lawyer", "solicitor", "attorney", "notary", "judge", "magistrate", "clerk", "scribe"];

    internal static (string Name, string? Tag) Recipient(DraftTemplate template, CaseContext context)
    {
        var client = context.Case?.ClientName ?? "";
        if (template.Recipient == RecipientRule.Client)
        {
            return string.IsNullOrWhiteSpace(client) ? ("[[MISSING: client name]]", null) : (client, null);
        }

        var parties = context.Facts
            .Where(f => f.Fact.Kind == FactKind.Party && !SameName(f.Fact.Value, client))
            .Where(f => !NonPartyRoles.Any(r => f.Fact.Label.Contains(r, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(f => Key(f.Fact.Value))
            .Select(g => g.OrderByDescending(f => f.Fact.Confidence).First())
            .ToList();

        return parties.Count switch
        {
            1 => (parties[0].Fact.Value, parties[0].Tag),
            0 => ("[[MISSING: recipient (the opposing party)]]", null),
            _ => ($"[[MISSING: recipient — one of {string.Join(", ", parties.Select(p => p.Fact.Value))}]]", null)
        };
    }

    private static (string Tag, ExtractedFact Fact)? FindAddress(string recipient, CaseContext context) =>
        context.Facts
            .Where(f => f.Fact.Kind == FactKind.Address && AddressBelongsTo(f.Fact.Evidence, recipient, f.Fact.Value))
            .Select(f => ((string Tag, ExtractedFact Fact)?)f)
            .FirstOrDefault();

    /// <summary>
    /// An address belongs to a person only when the evidence attaches it directly to their name —
    /// "Vikram Singh, residing at Unit 7B…" — with no other name in between. Mentioning both in one sentence
    /// ("between Asha Rao, residing at 14 Lake View Road, and Vikram Singh") is not enough.
    /// </summary>
    internal static bool AddressBelongsTo(string evidence, string person, string address)
    {
        var nameAt = evidence.IndexOf(person, StringComparison.OrdinalIgnoreCase);
        var addressAt = evidence.IndexOf(address, StringComparison.OrdinalIgnoreCase);
        if (nameAt < 0 || addressAt < 0) return false;
        var gapStart = nameAt + person.Length;
        if (addressAt < gapStart) return false;
        var gap = evidence[gapStart..addressAt];
        return gap.Length <= 60 && !TwoCapitalisedWords().IsMatch(gap);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b[A-Z][a-z]+\s+[A-Z][a-z]+\b")]
    private static partial System.Text.RegularExpressions.Regex TwoCapitalisedWords();

    private static bool SameName(string a, string b)
    {
        var ka = Key(a);
        var kb = Key(b);
        return ka.Length > 0 && kb.Length > 0 && (ka == kb || ka.Contains(kb) || kb.Contains(ka));
    }

    private static string Key(string name) => new(name.ToLowerInvariant().Where(char.IsLetter).ToArray());
}
