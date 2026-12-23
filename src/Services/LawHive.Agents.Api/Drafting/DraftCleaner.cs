using System.Text.RegularExpressions;
using LawHive.Agents.Api.Verification;

namespace LawHive.Agents.Api.Drafting;

/// <summary>Deterministic clean-up of model output before verification.</summary>
public static partial class DraftCleaner
{
    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraBlankLines();

    /// <summary>
    /// Removes lines a model repeated verbatim. Small models sometimes loop and re-emit whole sections; in a legal
    /// document an identical substantive line appearing twice is an artefact, never intended. Table rows are kept.
    /// </summary>
    public static (string Text, int Removed) RemoveRepetition(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (text, 0);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<string>();
        var removed = 0;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            var key = TextMatching.Normalize(trimmed);
            var dedupable = key.Length >= 12 && !trimmed.StartsWith('|') && key.Any(char.IsLetter);
            if (dedupable && !seen.Add(key))
            {
                removed++;
                continue;
            }
            kept.Add(line.TrimEnd());
        }

        // Short headings are exempt above (sub-headings legitimately repeat), but a repeated heading whose section is
        // now empty is the residue of a loop.
        var headings = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < kept.Count; i++)
        {
            var t = kept[i].Trim();
            if (!t.StartsWith('#')) continue;
            var key = TextMatching.Normalize(t);
            if (headings.Add(key)) continue;
            var next = kept.Skip(i + 1).FirstOrDefault(l => l.Trim().Length > 0)?.Trim();
            if (next is null || next.StartsWith('#'))
            {
                kept.RemoveAt(i--);
                removed++;
            }
        }
        return (ExtraBlankLines().Replace(string.Join('\n', kept), "\n\n").Trim(), removed);
    }

    /// <summary>Strips header lines a model wrote despite being told the header is generated (date/to/address/subject/letterhead).</summary>
    public static string StripModelHeader(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n').ToList();
        var index = 0;
        while (index < lines.Count)
        {
            var t = lines[index].Trim().TrimStart('*').Trim();
            if (t.Length == 0 || HeaderLine().IsMatch(t)) { index++; continue; }
            break;
        }
        return string.Join('\n', lines.Skip(index)).Trim();
    }

    [GeneratedRegex(@"^(\[?(firm )?letterhead[^\]]*\]?|(date|dated|to|recipient|address|subject|re|ref|reference|from)\s*\**\s*:.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderLine();
}
