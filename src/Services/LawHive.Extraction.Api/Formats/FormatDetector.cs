using System.Text;

namespace LawHive.Extraction.Api.Formats;

public enum FileFormat
{
    Unknown,
    Pdf,
    Png,
    Jpeg,
    Tiff,
    Bmp,
    Gif,
    Webp,
    Docx,
    Eml,
    Msg,
    Text,
    Html,
    Rtf
}

/// <summary>Detects file formats from magic bytes first, falling back to the extension only when content is ambiguous.</summary>
public static class FormatDetector
{
    public static bool IsImage(FileFormat f) => f is FileFormat.Png or FileFormat.Jpeg or FileFormat.Tiff or FileFormat.Bmp or FileFormat.Gif or FileFormat.Webp;

    public static FileFormat Detect(ReadOnlySpan<byte> bytes, string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();

        if (bytes.StartsWith("%PDF"u8)) return FileFormat.Pdf;
        // Some PDFs carry junk before the header; spec allows it within the first 1 KB.
        if (bytes.Length > 5 && bytes[..Math.Min(1024, bytes.Length)].IndexOf("%PDF-"u8) >= 0) return FileFormat.Pdf;
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })) return FileFormat.Png;
        if (bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return FileFormat.Jpeg;
        if (bytes.StartsWith("II*\0"u8) || bytes.StartsWith("MM\0*"u8)) return FileFormat.Tiff;
        if (bytes.StartsWith("BM"u8) && ext is ".bmp" or ".dib" or "") return FileFormat.Bmp;
        if (bytes.StartsWith("GIF8"u8)) return FileFormat.Gif;
        if (bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return FileFormat.Webp;
        if (bytes.StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
        {
            // OLE compound file: Outlook .msg (legacy .doc/.xls are not supported).
            return ext is ".doc" or ".xls" or ".ppt" ? FileFormat.Unknown : FileFormat.Msg;
        }
        if (bytes.StartsWith("PK\x03\x04"u8))
        {
            if (ext == ".docx" || ContainsAscii(bytes, "word/")) return FileFormat.Docx;
            return FileFormat.Unknown;
        }
        if (bytes.StartsWith("{\\rtf"u8)) return FileFormat.Rtf;

        if (!LooksLikeText(bytes)) return FileFormat.Unknown;

        var head = Encoding.UTF8.GetString(bytes[..Math.Min(bytes.Length, 4096)]).TrimStart('﻿', ' ', '\r', '\n', '\t');
        if (ext == ".eml" || LooksLikeRfc822(head)) return FileFormat.Eml;
        if (ext is ".html" or ".htm" || head.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
            head.StartsWith("<html", StringComparison.OrdinalIgnoreCase)) return FileFormat.Html;
        return FileFormat.Text;
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> bytes, string value) =>
        bytes[..Math.Min(bytes.Length, 64 * 1024)].IndexOf(Encoding.ASCII.GetBytes(value)) >= 0;

    private static bool LooksLikeText(ReadOnlySpan<byte> bytes)
    {
        var sample = bytes[..Math.Min(bytes.Length, 8192)];
        if (sample.Length == 0) return true;
        var control = 0;
        foreach (var b in sample)
        {
            if (b == 0) return false;
            if (b < 0x09 || (b > 0x0D && b < 0x20)) control++;
        }
        return control <= sample.Length / 50;
    }

    private static readonly string[] Rfc822Headers = ["from:", "to:", "subject:", "date:", "received:", "return-path:", "mime-version:", "message-id:", "delivered-to:"];

    private static bool LooksLikeRfc822(string head)
    {
        var lines = head.Split('\n', 30);
        var headerHits = 0;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) break;
            if (Rfc822Headers.Any(h => line.StartsWith(h, StringComparison.OrdinalIgnoreCase))) headerHits++;
        }
        // Real MIME messages start with headers; an OCR'd printout does not have Received/MIME headers at the top.
        return headerHits >= 3 && (head.Contains("MIME-Version:", StringComparison.OrdinalIgnoreCase) ||
                                   head.Contains("Received:", StringComparison.OrdinalIgnoreCase) ||
                                   head.Contains("Message-ID:", StringComparison.OrdinalIgnoreCase));
    }
}
