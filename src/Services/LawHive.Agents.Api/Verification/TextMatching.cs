using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LawHive.Agents.Api.Verification;

/// <summary>Shared normalisation used when checking that model output is supported by source text.</summary>
public static partial class TextMatching
{
    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "but", "by", "for", "from", "has", "have", "had", "he", "her", "his",
        "in", "into", "is", "it", "its", "of", "on", "or", "our", "she", "so", "that", "the", "their", "them", "this", "to",
        "was", "we", "were", "which", "who", "will", "with", "would", "you", "your", "shall", "may", "not", "no", "any", "all",
        "such", "said", "upon", "under", "per", "than", "there", "these", "those", "being", "also", "been", "only", "very"
    };

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"\d[\d,]*(?:\.\d+)?")]
    private static partial Regex NumberToken();

    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
        {
            sb.Append(c switch
            {
                '‘' or '’' or '`' => '\'',
                '“' or '”' => '"',
                '–' or '—' => '-',
                _ when char.IsWhiteSpace(c) => ' ',
                _ => char.ToLowerInvariant(c)
            });
        }
        return MultiSpace().Replace(sb.ToString(), " ").Trim();
    }

    [GeneratedRegex(@" {2,}")]
    private static partial Regex MultiSpace();

    public static List<string> Words(string text) =>
        Word().Matches(Normalize(text)).Select(m => m.Value).ToList();

    public static List<string> ContentWords(string text) =>
        Words(text).Where(w => w.Length > 1 && !Stop.Contains(w)).ToList();

    /// <summary>Numbers normalised so "5,000" == "5000" == "5000.00".</summary>
    public static HashSet<string> Numbers(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in NumberToken().Matches(text))
        {
            var raw = m.Value.TrimEnd('.', ',');
            var clean = raw.Replace(",", "");
            if (decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
            {
                set.Add(value.ToString("0.##", CultureInfo.InvariantCulture));
            }
        }
        return set;
    }

    /// <summary>
    /// Best fraction of <paramref name="needle"/>'s words found, in order-insensitive form, inside any window of
    /// <paramref name="haystack"/> of comparable length. 1.0 means every word is present locally.
    /// </summary>
    public static double WindowCoverage(string needle, string haystack)
    {
        var n = Words(needle);
        if (n.Count == 0) return 0;
        var normalizedHaystack = Normalize(haystack);
        if (normalizedHaystack.Contains(Normalize(needle), StringComparison.Ordinal)) return 1.0;

        var h = Words(haystack);
        if (h.Count == 0) return 0;
        var need = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var w in n) need[w] = need.GetValueOrDefault(w) + 1;

        var window = Math.Min(h.Count, (int)Math.Ceiling(n.Count * 1.3) + 2);
        var have = new Dictionary<string, int>(StringComparer.Ordinal);
        var matched = 0;
        var best = 0;

        for (var i = 0; i < h.Count; i++)
        {
            var add = h[i];
            if (need.TryGetValue(add, out var required))
            {
                var count = have.GetValueOrDefault(add) + 1;
                have[add] = count;
                if (count <= required) matched++;
            }
            if (i >= window)
            {
                var remove = h[i - window];
                if (need.TryGetValue(remove, out var req))
                {
                    var count = have[remove];
                    if (count <= req) matched--;
                    have[remove] = count - 1;
                }
            }
            best = Math.Max(best, matched);
        }
        return (double)best / n.Count;
    }
}
