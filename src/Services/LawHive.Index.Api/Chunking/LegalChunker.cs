using System.Text;
using System.Text.RegularExpressions;
using LawHive.Contracts;

namespace LawHive.Index.Api.Chunking;

public sealed record TextChunk(int PageNumber, int Ordinal, string Text, double Confidence);

/// <summary>
/// Structure-aware chunker for legal text: paragraph first, then sentence (without breaking on
/// "No.", "v.", "Sec.", "U.S." and similar legal abbreviations), then words. Chunks stay within a
/// single page and overlap slightly so a clause split across chunks is still retrievable whole.
/// </summary>
public static partial class LegalChunker
{
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "no", "nos", "v", "vs", "sec", "secs", "art", "arts", "para", "paras", "cl", "ch", "pp", "p", "inc", "ltd", "co", "corp",
        "llc", "llp", "plc", "mr", "mrs", "ms", "dr", "st", "jr", "sr", "hon", "esq", "u.s", "u.k", "e.g", "i.e", "cf", "etc", "et al",
        "jan", "feb", "mar", "apr", "jun", "jul", "aug", "sep", "sept", "oct", "nov", "dec", "approx", "dept", "govt", "ord", "reg", "regs",
        "s", "ss", "r", "o", "j", "lj", "cj", "adv", "fig", "vol", "ed", "rev", "ibid", "id", "supra"
    };

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex ParagraphBreak();

    [GeneratedRegex(@"(?<=[.!?;:])\s+(?=[""'(\[]?[\p{Lu}\p{N}§])")]
    private static partial Regex SentenceBoundary();

    public static IReadOnlyList<TextChunk> Chunk(IReadOnlyList<PageText> pages, int chunkSize, int overlap)
    {
        if (chunkSize < 200) throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be at least 200 characters.");
        overlap = Math.Clamp(overlap, 0, chunkSize / 2);
        var result = new List<TextChunk>();

        foreach (var page in pages.OrderBy(p => p.PageNumber))
        {
            if (string.IsNullOrWhiteSpace(page.Text)) continue;
            var ordinal = 0;
            var current = new StringBuilder();

            foreach (var segment in Segments(page.Text, chunkSize))
            {
                if (current.Length > 0 && current.Length + 1 + segment.Length > chunkSize)
                {
                    var text = current.ToString().Trim();
                    result.Add(new TextChunk(page.PageNumber, ordinal++, text, page.Confidence));
                    current.Clear();
                    var tail = Tail(text, overlap);
                    if (tail.Length > 0) current.Append(tail).Append(' ');
                }
                if (current.Length > 0 && current[^1] != ' ' && current[^1] != '\n') current.Append('\n');
                current.Append(segment);
            }

            var last = current.ToString().Trim();
            if (last.Length > 0 && (ordinal == 0 || last.Length > overlap + 20))
            {
                result.Add(new TextChunk(page.PageNumber, ordinal, last, page.Confidence));
            }
        }
        return result;
    }

    /// <summary>Breaks text into segments no longer than <paramref name="max"/>: paragraphs, else sentences, else word runs.</summary>
    internal static IEnumerable<string> Segments(string text, int max)
    {
        foreach (var raw in ParagraphBreak().Split(text))
        {
            var paragraph = raw.Trim();
            if (paragraph.Length == 0) continue;
            if (paragraph.Length <= max)
            {
                yield return paragraph;
                continue;
            }
            foreach (var sentence in SplitSentences(paragraph))
            {
                if (sentence.Length <= max)
                {
                    yield return sentence;
                    continue;
                }
                foreach (var piece in SplitWords(sentence, max)) yield return piece;
            }
        }
    }

    internal static IEnumerable<string> SplitSentences(string paragraph)
    {
        var parts = SentenceBoundary().Split(paragraph);
        var pending = new StringBuilder();
        foreach (var part in parts)
        {
            if (pending.Length > 0) pending.Append(' ');
            pending.Append(part);
            if (!EndsWithAbbreviation(part))
            {
                yield return pending.ToString().Trim();
                pending.Clear();
            }
        }
        if (pending.Length > 0) yield return pending.ToString().Trim();
    }

    private static bool EndsWithAbbreviation(string sentence)
    {
        var trimmed = sentence.TrimEnd();
        if (!trimmed.EndsWith('.')) return false;
        var lastSpace = trimmed.LastIndexOfAny([' ', '\n', '(']);
        var word = trimmed[(lastSpace + 1)..^1].Trim('.', '"', '\'');
        return word.Length > 0 && (Abbreviations.Contains(word) || (word.Length == 1 && char.IsLetter(word[0])));
    }

    private static IEnumerable<string> SplitWords(string text, int max)
    {
        var sb = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (sb.Length + word.Length + 1 > max && sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(word.Length > max ? word[..max] : word);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>Overlap text taken from the end of a chunk, starting on a word boundary.</summary>
    internal static string Tail(string text, int overlap)
    {
        if (overlap <= 0 || text.Length <= overlap) return overlap <= 0 ? "" : text;
        var start = text.Length - overlap;
        var space = text.IndexOf(' ', start);
        return space < 0 ? "" : text[(space + 1)..];
    }
}
