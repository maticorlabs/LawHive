using System.Text;
using System.Text.RegularExpressions;

namespace LawHive.Agents.Api.Verification;

/// <summary>
/// Deterministic citation repair for models that state correct facts but omit citation tags (common with small local
/// models). For each uncited sentence it looks for the source — or pair of sources — that fully supports it under the
/// verifier's own rules (every number, date and name present, solid word overlap) and appends that citation.
/// Sentences without such support are left uncited, so the verifier still flags them. It never invents support.
/// </summary>
public static partial class CitationLinker
{
    public sealed record Result(string Content, int Attached);

    [GeneratedRegex(@"\[(?:[SF]\d+)(?:\s*[,;]\s*[SF]?\d+)*\]")]
    private static partial Regex ExistingCitation();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z""(\[])")]
    private static partial Regex SentenceSplit();

    public static Result Link(string content, IReadOnlyDictionary<string, string> sources, string dateOrder = "DMY")
    {
        if (string.IsNullOrWhiteSpace(content) || sources.Count == 0) return new(content, 0);

        var sourceWords = sources.ToDictionary(kv => kv.Key, kv => TextMatching.ContentWords(kv.Value).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        var attached = 0;
        var lines = content.Split('\n');

        for (var li = 0; li < lines.Length; li++)
        {
            var line = lines[li];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('|') || trimmed.StartsWith("---")) continue;

            var indent = line[..(line.Length - trimmed.Length)];
            var sentences = SentenceSplit().Split(trimmed);
            var changed = false;
            for (var si = 0; si < sentences.Length; si++)
            {
                var tags = FindSupport(sentences[si], trimmed, sources, sourceWords, dateOrder);
                if (tags is null) continue;
                sentences[si] = Append(sentences[si], tags);
                attached++;
                changed = true;
            }
            if (changed) lines[li] = indent + string.Join(' ', sentences);
        }
        return new(string.Join('\n', lines), attached);
    }

    private static IReadOnlyList<string>? FindSupport(
        string sentence, string paragraph, IReadOnlyDictionary<string, string> sources, Dictionary<string, HashSet<string>> sourceWords, string dateOrder)
    {
        if (ExistingCitation().IsMatch(sentence)) return null;
        var claim = CitationVerifier.Clean(sentence).TrimStart('-', '*', '•', ' ', '>');
        if (CitationVerifier.IsBoilerplate(claim)) return null;
        var words = TextMatching.ContentWords(claim);
        if (words.Count < 4) return null;

        // A sentence relying on "clause N" is cited to the source that contains that clause — provided the clause is
        // relevant to the paragraph and the sentence's numbers, dates and names still hold against it.
        if (CitationVerifier.HasClauseReference(claim))
        {
            var context = CitationVerifier.Clean(paragraph);
            foreach (var (tag, text) in sources.OrderBy(kv => TagOrder(kv.Key)))
            {
                if (!CitationVerifier.ClauseReferencesSupportedBy(claim, context, text)) continue;
                if (CitationVerifier.CheckSupport(claim, text, dateOrder, out var severity) is null || severity == "Low") return [tag];
            }
        }

        var ranked = sourceWords
            .Select(kv => (Tag: kv.Key, Overlap: words.Count(kv.Value.Contains) / (double)words.Count))
            .Where(x => x.Overlap > 0)
            .OrderByDescending(x => x.Overlap)
            .ThenBy(x => x.Tag, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ranked.Count == 0) return null;

        var factual = CitationVerifier.IsFactual(claim);
        // Non-factual sentences only get a pointer when one source clearly carries them.
        if (!factual && ranked[0].Overlap < 0.5) return null;

        foreach (var (tag, _) in ranked.Take(3))
        {
            if (CitationVerifier.CheckSupport(claim, sources[tag], dateOrder, out _) is null) return [tag];
        }

        if (!factual) return null;
        var top = ranked.Take(4).ToList();
        for (var i = 0; i < top.Count; i++)
        {
            for (var j = i + 1; j < top.Count; j++)
            {
                var combined = sources[top[i].Tag] + "\n" + sources[top[j].Tag];
                if (CitationVerifier.CheckSupport(claim, combined, dateOrder, out _) is null)
                {
                    return new[] { top[i].Tag, top[j].Tag }.OrderBy(TagOrder).ToList();
                }
            }
        }
        return null;
    }

    private static (int, int) TagOrder(string tag) => (tag[0] == 'S' ? 0 : 1, int.TryParse(tag[1..], out var n) ? n : int.MaxValue);

    private static string Append(string sentence, IReadOnlyList<string> tags)
    {
        var citation = new StringBuilder();
        foreach (var t in tags) citation.Append('[').Append(t).Append(']');
        var end = sentence.TrimEnd();
        return end.Length > 0 && end[^1] is '.' or '!' or '?' or ':' or ';'
            ? $"{end[..^1]} {citation}{end[^1]}"
            : $"{end} {citation}";
    }
}
