using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace LawHive.Extraction.Api.Text;

/// <summary>
/// Normalises raw extracted/OCR text so it is consistent for search, fact extraction and citation checks,
/// without changing meaning (no spelling "correction" — archaic spellings are preserved).
/// </summary>
public static partial class TextNormalizer
{
    private static readonly (string From, string To)[] Ligatures =
    [
        ("ﬀ", "ff"), ("ﬁ", "fi"), ("ﬂ", "fl"), ("ﬃ", "ffi"), ("ﬄ", "ffl"),
        ("ﬅ", "st"), ("ﬆ", "st"), ("ſ", "s"), // long s (ſ) in pre-1800s printing
        ("‘", "'"), ("’", "'"), ("‚", "'"), ("‛", "'"),
        ("“", "\""), ("”", "\""), ("„", "\""), ("«", "\""), ("»", "\""),
        (" ", " "), (" ", " "), (" ", " "), (" ", " "), (" ", " "), (" ", " "),
        ("­", ""), ("​", ""), ("‌", ""), ("‍", ""), ("﻿", ""),
        ("‐", "-"), ("‑", "-"), ("−", "-")
    ];

    [GeneratedRegex(@"(\p{Ll})-[ \t]*\r?\n[ \t]*(\p{Ll})")]
    private static partial Regex HyphenatedLineBreak();

    [GeneratedRegex(@"[ \t\f\v]+")]
    private static partial Regex HorizontalWhitespace();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyNewlines();

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Normalize(NormalizationForm.FormC));
        foreach (var (from, to) in Ligatures) sb.Replace(from, to);
        sb.Replace("\r\n", "\n").Replace('\r', '\n');

        // Strip control characters except newline and tab.
        for (var i = sb.Length - 1; i >= 0; i--)
        {
            var c = sb[i];
            if (c != '\n' && c != '\t' && (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.PrivateUse))
            {
                sb.Remove(i, 1);
            }
        }

        var s = sb.ToString();
        s = HyphenatedLineBreak().Replace(s, "$1$2");
        s = HorizontalWhitespace().Replace(s, " ");
        s = string.Join('\n', s.Split('\n').Select(l => l.Trim()));
        s = ManyNewlines().Replace(s, "\n\n");
        return s.Trim();
    }

    [GeneratedRegex(@"<(script|style|head)[^>]*>.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlNoise();

    [GeneratedRegex(@"<\s*(br|/p|/div|/tr|/li|/h[1-6]|/table|/blockquote)\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreaks();

    [GeneratedRegex(@"<\s*(td|th)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlCells();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTags();

    public static string HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var s = HtmlNoise().Replace(html, " ");
        s = HtmlBreaks().Replace(s, "\n");
        s = HtmlCells().Replace(s, " | ");
        s = HtmlTags().Replace(s, "");
        return Normalize(WebUtility.HtmlDecode(s));
    }

    /// <summary>Letter count and share of "garbage" glyphs, used to decide whether a PDF text layer is trustworthy.</summary>
    public static (int Letters, double GarbageRatio) Quality(string? text)
    {
        if (string.IsNullOrEmpty(text)) return (0, 1);
        int letters = 0, garbage = 0, visible = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            visible++;
            if (char.IsLetter(c)) letters++;
            else if (c == '�' || char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate)
            {
                garbage++;
            }
        }
        return (letters, visible == 0 ? 1 : (double)garbage / visible);
    }
}
