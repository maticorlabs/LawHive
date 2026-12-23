using System.Text;
using LawHive.Contracts;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Text;
using MimeKit;
using MsgReader.Outlook;

namespace LawHive.Extraction.Api.Extractors;

/// <summary>RFC-822 (.eml) via MimeKit and Outlook (.msg) via MsgReader, including attachments for recursive extraction.</summary>
public sealed class EmailExtractor : IDocumentExtractor
{
    public IReadOnlySet<FileFormat> Formats { get; } = new HashSet<FileFormat> { FileFormat.Eml, FileFormat.Msg };

    public async Task<ExtractorOutput> ExtractAsync(ExtractionInput input, CancellationToken cancellationToken) =>
        input.Format == FileFormat.Msg ? ExtractMsg(input) : await ExtractEmlAsync(input, cancellationToken);

    private static async Task<ExtractorOutput> ExtractEmlAsync(ExtractionInput input, CancellationToken ct)
    {
        using var stream = new MemoryStream(input.Bytes, writable: false);
        var message = await MimeMessage.LoadAsync(stream, ct);

        var meta = new EmailMetadata(
            message.From.ToString(),
            message.To.Mailboxes.Select(m => m.ToString()).ToList(),
            message.Cc.Mailboxes.Select(m => m.ToString()).ToList(),
            message.Subject,
            message.Date == DateTimeOffset.MinValue ? null : message.Date,
            message.MessageId);

        var body = !string.IsNullOrWhiteSpace(message.TextBody) ? message.TextBody : TextNormalizer.HtmlToText(message.HtmlBody);

        var attachments = new List<EmbeddedFile>();
        foreach (var entity in message.Attachments)
        {
            using var ms = new MemoryStream();
            switch (entity)
            {
                case MessagePart { Message: { } inner } rfc822:
                    await inner.WriteToAsync(ms, ct);
                    attachments.Add(new EmbeddedFile(rfc822.ContentDisposition?.FileName ?? "attached-message.eml", "message/rfc822", ms.ToArray()));
                    break;
                case MimePart part when part.Content is not null:
                    await part.Content.DecodeToAsync(ms, ct);
                    attachments.Add(new EmbeddedFile(part.FileName ?? "attachment", part.ContentType.MimeType, ms.ToArray()));
                    break;
            }
        }

        return new ExtractorOutput([Page(meta, body, attachments.Select(a => a.FileName))], meta, attachments);
    }

    private static ExtractorOutput ExtractMsg(ExtractionInput input)
    {
        using var stream = new MemoryStream(input.Bytes, writable: false);
        using var message = new Storage.Message(stream, FileAccess.Read, false);

        var recipients = message.Recipients ?? [];
        var meta = new EmailMetadata(
            FormatAddress(message.Sender?.DisplayName, message.Sender?.Email),
            recipients.Where(r => r.Type is null or RecipientType.To).Select(r => FormatAddress(r.DisplayName, r.Email)).OfType<string>().ToList(),
            recipients.Where(r => r.Type == RecipientType.Cc).Select(r => FormatAddress(r.DisplayName, r.Email)).OfType<string>().ToList(),
            message.Subject,
            message.SentOn,
            message.Id);

        var body = !string.IsNullOrWhiteSpace(message.BodyText) ? message.BodyText : TextNormalizer.HtmlToText(message.BodyHtml);

        var attachments = new List<EmbeddedFile>();
        foreach (var item in message.Attachments ?? [])
        {
            switch (item)
            {
                case Storage.Attachment { Data: { Length: > 0 } data } a when !a.IsContactPhoto:
                    attachments.Add(new EmbeddedFile(a.FileName ?? "attachment", a.MimeType, data));
                    break;
                case Storage.Message nested:
                    using (var ms = new MemoryStream())
                    {
                        nested.Save(ms);
                        attachments.Add(new EmbeddedFile((nested.Subject ?? "attached-message") + ".msg", "application/vnd.ms-outlook", ms.ToArray()));
                    }
                    break;
            }
        }

        return new ExtractorOutput([Page(meta, body, attachments.Select(a => a.FileName))], meta, attachments);
    }

    private static ExtractedPage Page(EmailMetadata meta, string? body, IEnumerable<string> attachmentNames)
    {
        var sb = new StringBuilder();
        sb.Append("From: ").AppendLine(meta.From);
        if (meta.To.Count > 0) sb.Append("To: ").AppendLine(string.Join("; ", meta.To));
        if (meta.Cc.Count > 0) sb.Append("Cc: ").AppendLine(string.Join("; ", meta.Cc));
        if (meta.Date is { } date) sb.Append("Date: ").AppendLine(date.ToString("dddd, d MMMM yyyy HH:mm zzz", System.Globalization.CultureInfo.InvariantCulture));
        sb.Append("Subject: ").AppendLine(meta.Subject);
        var names = attachmentNames.ToList();
        if (names.Count > 0) sb.Append("Attachments: ").AppendLine(string.Join("; ", names));
        sb.AppendLine().Append(body);
        return new ExtractedPage(1, TextNormalizer.Normalize(sb.ToString()), 1.0, ExtractionEngine.Native, []);
    }

    private static string? FormatAddress(string? name, string? email) =>
        (name, email) switch
        {
            ({ Length: > 0 } n, { Length: > 0 } e) when !string.Equals(n, e, StringComparison.OrdinalIgnoreCase) => $"{n} <{e}>",
            (_, { Length: > 0 } e) => e,
            ({ Length: > 0 } n, _) => n,
            _ => null
        };
}
