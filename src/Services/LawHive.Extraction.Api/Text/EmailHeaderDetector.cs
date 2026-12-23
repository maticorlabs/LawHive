using System.Globalization;
using System.Text.RegularExpressions;
using LawHive.Contracts;

namespace LawHive.Extraction.Api.Text;

/// <summary>
/// Recognises printed/scanned emails (Outlook/Gmail printouts) in OCR text and lifts their headers
/// into structured metadata so the sender, recipients and sent date become first-class facts.
/// </summary>
public static partial class EmailHeaderDetector
{
    [GeneratedRegex(@"^\s*(From|Sent|Date|To|Cc|CC|Subject|Subj|Re)\s*[:;]\s*(.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex HeaderLine();

    private static readonly string[] DateFormats =
    [
        "dddd, MMMM d, yyyy h:mm tt", "dddd, MMMM d, yyyy H:mm", "dddd, d MMMM yyyy HH:mm", "dddd, d MMMM yyyy h:mm tt",
        "ddd, d MMM yyyy HH:mm:ss zzz", "ddd, MMM d, yyyy 'at' h:mm tt", "ddd, MMM d, yyyy, h:mm tt",
        "d MMMM yyyy HH:mm", "MMMM d, yyyy h:mm tt", "dd/MM/yyyy HH:mm", "MM/dd/yyyy h:mm tt", "yyyy-MM-dd HH:mm"
    ];

    public static EmailMetadata? TryDetect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var head = string.Join('\n', text.Split('\n').Take(40));
        string? from = null, sent = null, subject = null;
        var to = new List<string>();
        var cc = new List<string>();

        foreach (Match m in HeaderLine().Matches(head))
        {
            var key = m.Groups[1].Value.ToLowerInvariant();
            var value = m.Groups[2].Value.Trim();
            switch (key)
            {
                case "from": from ??= value; break;
                case "sent" or "date": sent ??= value; break;
                case "to": to.AddRange(SplitRecipients(value)); break;
                case "cc": cc.AddRange(SplitRecipients(value)); break;
                case "subject" or "subj" or "re": subject ??= value; break;
            }
        }

        var signals = (from is not null ? 1 : 0) + (to.Count > 0 ? 1 : 0) + (sent is not null ? 1 : 0) + (subject is not null ? 1 : 0);
        if (from is null || signals < 3) return null;
        return new EmailMetadata(from, to, cc, subject, ParseDate(sent), null);
    }

    internal static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = value.Replace(" at ", " ", StringComparison.OrdinalIgnoreCase).Trim();
        if (DateTimeOffset.TryParseExact(cleaned, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var exact))
            return exact;
        if (DateTimeOffset.TryParse(cleaned, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed;
        return null;
    }

    private static IEnumerable<string> SplitRecipients(string value) =>
        value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
             .Where(v => v.Length > 1);
}
