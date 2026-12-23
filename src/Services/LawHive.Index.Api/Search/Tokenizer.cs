using System.Text.RegularExpressions;

namespace LawHive.Index.Api.Search;

/// <summary>
/// Lexical tokenizer that keeps legal identifiers intact ("2:23-cv-01234", "§1983", "5,000.00", "u.s.c")
/// while also emitting their parts, so both exact and partial references match.
/// </summary>
public static partial class Tokenizer
{
    [GeneratedRegex(@"[\p{L}\p{N}§]+(?:[.\-/:,'][\p{L}\p{N}]+)*")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"[.\-/:,']")]
    private static partial Regex Separators();

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "but", "by", "for", "from", "has", "have", "he", "her", "his", "i",
        "in", "into", "is", "it", "its", "of", "on", "or", "our", "she", "so", "than", "that", "the", "their", "them", "then",
        "there", "these", "they", "this", "to", "was", "we", "were", "what", "when", "where", "which", "who", "will", "with",
        "would", "you", "your", "do", "does", "did", "can", "could", "should", "about", "any", "all", "if", "not", "no"
    };

    public static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrEmpty(text)) return tokens;
        foreach (Match m in TokenPattern().Matches(text.ToLowerInvariant()))
        {
            var token = m.Value.Trim('\'');
            if (token.Length == 0) continue;
            var isCompound = Separators().IsMatch(token);
            if (!isCompound)
            {
                if (!StopWords.Contains(token)) tokens.Add(Stem(token));
                continue;
            }
            tokens.Add(token);
            foreach (var part in Separators().Split(token))
            {
                if (part.Length > 1 && !StopWords.Contains(part)) tokens.Add(Stem(part));
            }
        }
        return tokens;
    }

    /// <summary>Minimal, conservative English plural folding (agreements → agreement, parties → party).</summary>
    internal static string Stem(string token)
    {
        if (token.Length <= 3 || token.Any(char.IsDigit)) return token;
        if (token.EndsWith("ies") && token.Length > 4) return token[..^3] + "y";
        if (token.EndsWith("sses")) return token[..^2];
        if (token.EndsWith('s') && !token.EndsWith("ss") && !token.EndsWith("us") && !token.EndsWith("is")) return token[..^1];
        return token;
    }

    /// <summary>Tokens that look like identifiers (contain digits or §): case numbers, amounts, dates, statute sections.</summary>
    public static IEnumerable<string> Identifiers(string query) =>
        TokenPattern().Matches(query.ToLowerInvariant())
            .Select(m => m.Value)
            .Where(v => v.Length >= 2 && v.Any(c => char.IsDigit(c) || c == '§'))
            .Distinct();
}
