using System.Text;
using System.Text.RegularExpressions;
using LawHive.Contracts;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Text;

namespace LawHive.Extraction.Api.Extractors;

/// <summary>Plain text, HTML and RTF. Form-feed characters are honoured as page breaks.</summary>
public sealed partial class PlainTextExtractor : IDocumentExtractor
{
    public IReadOnlySet<FileFormat> Formats { get; } = new HashSet<FileFormat> { FileFormat.Text, FileFormat.Html, FileFormat.Rtf };

    public Task<ExtractorOutput> ExtractAsync(ExtractionInput input, CancellationToken cancellationToken)
    {
        var raw = Decode(input.Bytes);
        var text = input.Format switch
        {
            FileFormat.Html => TextNormalizer.HtmlToText(raw),
            FileFormat.Rtf => RtfToText(raw),
            _ => raw
        };

        var pages = text.Split('\f')
            .Select(TextNormalizer.Normalize)
            .Where(p => p.Length > 0)
            .Select((p, i) => new ExtractedPage(i + 1, p, 1.0, ExtractionEngine.Native, []))
            .ToList();
        if (pages.Count == 0) pages.Add(new ExtractedPage(1, "", 0, ExtractionEngine.Native, ["File contains no text"]));
        return Task.FromResult(new ExtractorOutput(pages));
    }

    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    [GeneratedRegex(@"\{\\\*[^{}]*(?:\{[^{}]*\}[^{}]*)*\}")]
    private static partial Regex RtfDestinations();

    [GeneratedRegex(@"\\'([0-9a-fA-F]{2})")]
    private static partial Regex RtfHex();

    [GeneratedRegex(@"\\u(-?\d+)\??")]
    private static partial Regex RtfUnicode();

    [GeneratedRegex(@"\\(par|line|sect|page)\b ?")]
    private static partial Regex RtfBreaks();

    [GeneratedRegex(@"\\tab\b ?")]
    private static partial Regex RtfTab();

    [GeneratedRegex(@"\\[a-zA-Z]+-?\d* ?")]
    private static partial Regex RtfControlWords();

    [GeneratedRegex(@"\{\\(fonttbl|colortbl|stylesheet|info)[^{}]*(?:\{[^{}]*\}[^{}]*)*\}")]
    private static partial Regex RtfTables();

    internal static string RtfToText(string rtf)
    {
        var s = RtfTables().Replace(rtf, "");
        s = RtfDestinations().Replace(s, "");
        s = RtfBreaks().Replace(s, "\n");
        s = RtfTab().Replace(s, "\t");
        s = RtfHex().Replace(s, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        s = RtfUnicode().Replace(s, m =>
        {
            var code = int.Parse(m.Groups[1].Value);
            return ((char)(code < 0 ? code + 65536 : code)).ToString();
        });
        s = RtfControlWords().Replace(s, "");
        s = s.Replace("\\{", "{").Replace("\\}", "}").Replace("\\\\", "\\").Replace("{", "").Replace("}", "");
        return s;
    }
}
