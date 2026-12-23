using System.Text;
using LawHive.Extraction.Api.Formats;
using LawHive.Extraction.Api.Imaging;
using LawHive.Extraction.Api.Text;

namespace LawHive.Extraction.Tests;

public class FormatDetectorTests
{
    [Theory]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, "a.bin", FileFormat.Pdf)]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A }, "scan", FileFormat.Png)]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "photo.jpg", FileFormat.Jpeg)]
    [InlineData(new byte[] { 0x49, 0x49, 0x2A, 0x00 }, "fax.tif", FileFormat.Tiff)]
    [InlineData(new byte[] { 0x4D, 0x4D, 0x00, 0x2A }, "fax.tif", FileFormat.Tiff)]
    [InlineData(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }, "mail.msg", FileFormat.Msg)]
    [InlineData(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }, "old.doc", FileFormat.Unknown)]
    [InlineData(new byte[] { 0x00, 0x01, 0x02, 0x03, 0x00 }, "blob.dat", FileFormat.Unknown)]
    public void DetectsByMagicBytes(byte[] bytes, string name, FileFormat expected)
    {
        Assert.Equal(expected, FormatDetector.Detect(bytes, name));
    }

    [Fact]
    public void DetectsDocxZip()
    {
        var bytes = Encoding.ASCII.GetBytes("PK\x03\x04....[Content_Types].xml....word/document.xml");
        Assert.Equal(FileFormat.Docx, FormatDetector.Detect(bytes, "contract"));
    }

    [Fact]
    public void DetectsRfc822EmailWithoutExtension()
    {
        var eml = "Received: from mx\r\nFrom: a@b.com\r\nTo: c@d.com\r\nSubject: Notice\r\nMIME-Version: 1.0\r\n\r\nBody";
        Assert.Equal(FileFormat.Eml, FormatDetector.Detect(Encoding.UTF8.GetBytes(eml), "message"));
    }

    [Fact]
    public void PlainLetterIsNotMistakenForEmail()
    {
        var letter = "From: The Landlord\nTo: The Tenant\nSubject: Rent\n\nPlease pay.";
        Assert.Equal(FileFormat.Text, FormatDetector.Detect(Encoding.UTF8.GetBytes(letter), "letter.txt"));
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>x</body></html>", "page", FileFormat.Html)]
    [InlineData("{\\rtf1\\ansi Hello}", "doc.rtf", FileFormat.Rtf)]
    [InlineData("Just some notes", "notes.txt", FileFormat.Text)]
    public void DetectsTextFormats(string content, string name, FileFormat expected)
    {
        Assert.Equal(expected, FormatDetector.Detect(Encoding.UTF8.GetBytes(content), name));
    }
}

public class TextNormalizerTests
{
    [Fact]
    public void ReplacesLigaturesLongSAndSmartQuotes()
    {
        Assert.Equal("first fluid \"Lease\" Conveyance's", TextNormalizer.Normalize("ﬁrst ﬂuid “Leaſe” Conveyance’s"));
    }

    [Fact]
    public void JoinsWordsHyphenatedAcrossLines()
    {
        Assert.Equal("the agreement was terminated", TextNormalizer.Normalize("the agree-\nment was termi-\r\nnated"));
    }

    [Fact]
    public void KeepsRealHyphensAndProperNouns()
    {
        Assert.Equal("Rolls-Royce and Smith-\nJones", TextNormalizer.Normalize("Rolls-Royce and Smith-\nJones"));
    }

    [Fact]
    public void CollapsesWhitespaceAndBlankLines()
    {
        Assert.Equal("a b\n\nc", TextNormalizer.Normalize("  a \t  b  \n\n\n\n  c  "));
    }

    [Fact]
    public void RemovesControlAndZeroWidthCharacters()
    {
        Assert.Equal("ab", TextNormalizer.Normalize("a\u0007​b"));
    }

    [Fact]
    public void HtmlToText_DropsScriptsAndKeepsStructure()
    {
        var text = TextNormalizer.HtmlToText("<html><head><style>p{}</style></head><body><p>Dear Sir,</p><script>x()</script><p>Pay &pound;500</p><table><tr><td>A</td><td>B</td></tr></table></body></html>");
        Assert.Contains("Dear Sir,", text);
        Assert.Contains("Pay £500", text);
        Assert.Contains("| A | B", text);
        Assert.DoesNotContain("x()", text);
    }

    [Fact]
    public void Quality_DetectsGarbageTextLayers()
    {
        Assert.True(TextNormalizer.Quality("Valid legal text here").GarbageRatio < 0.05);
        Assert.True(TextNormalizer.Quality("��ab").GarbageRatio > 0.5);
        Assert.Equal(0, TextNormalizer.Quality("   ").Letters);
    }
}

public class EmailHeaderDetectorTests
{
    [Fact]
    public void ParsesOutlookPrintout()
    {
        var ocr = "From: Rajesh Gupta <rajesh@apexbuild.in>\nSent: Monday, March 4, 2024 10:15 AM\nTo: Priya Sharma; legal@firm.com\nCc: accounts@apexbuild.in\nSubject: Final invoice and handover\n\nDear Priya, ...";
        var meta = EmailHeaderDetector.TryDetect(ocr);
        Assert.NotNull(meta);
        Assert.Equal("Rajesh Gupta <rajesh@apexbuild.in>", meta!.From);
        Assert.Equal(["Priya Sharma", "legal@firm.com"], meta.To);
        Assert.Single(meta.Cc);
        Assert.Equal("Final invoice and handover", meta.Subject);
        Assert.Equal(new DateTime(2024, 3, 4, 10, 15, 0), meta.Date!.Value.DateTime);
    }

    [Fact]
    public void IgnoresOrdinaryLetters()
    {
        Assert.Null(EmailHeaderDetector.TryDetect("Dear Sir,\nRe: your claim\nWe write on behalf of our client."));
    }
}

public class BmpWriterTests
{
    [Fact]
    public void WritesValidBottomUpBmpWithPaddingAndWhiteComposite()
    {
        // 3x2 image: row 0 = opaque red, transparent, opaque blue; row 1 = black x3
        byte[] bgra =
        [
            0, 0, 255, 255,   0, 0, 0, 0,   255, 0, 0, 255,
            0, 0, 0, 255,     0, 0, 0, 255, 0, 0, 0, 255
        ];
        var bmp = BmpWriter.FromBgra(bgra, 3, 2);

        Assert.Equal((byte)'B', bmp[0]);
        Assert.Equal((byte)'M', bmp[1]);
        Assert.Equal(bmp.Length, BitConverter.ToInt32(bmp, 2));
        Assert.Equal(3, BitConverter.ToInt32(bmp, 18));
        Assert.Equal(2, BitConverter.ToInt32(bmp, 22));
        Assert.Equal(24, BitConverter.ToInt16(bmp, 28));

        const int rowSize = 12; // 3 px * 3 bytes = 9, padded to 12
        var topRow = 54 + rowSize; // bottom-up: image row 0 is stored last
        Assert.Equal(new byte[] { 0, 0, 255 }, bmp[topRow..(topRow + 3)]);            // red
        Assert.Equal(new byte[] { 255, 255, 255 }, bmp[(topRow + 3)..(topRow + 6)]);  // transparent → white paper
        Assert.Equal(new byte[] { 0, 0, 0 }, bmp[54..57]);                             // black row first
    }

    [Fact]
    public void RejectsShortBuffer()
    {
        Assert.Throws<ArgumentException>(() => BmpWriter.FromBgra(new byte[4], 2, 2));
    }
}
