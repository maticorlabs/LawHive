using System.Buffers.Binary;

namespace LawHive.Extraction.Api.Imaging;

/// <summary>
/// Encodes raw BGRA pixels (as produced by PDFium) into a 24-bit BMP that Leptonica can load,
/// compositing transparent areas onto white paper. Avoids a dependency on a full imaging library.
/// </summary>
public static class BmpWriter
{
    public static byte[] FromBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (bgra.Length < width * height * 4) throw new ArgumentException("Pixel buffer too small", nameof(bgra));

        var rowSize = (width * 3 + 3) & ~3;
        var pixelBytes = rowSize * height;
        const int headerSize = 14 + 40;
        var file = new byte[headerSize + pixelBytes];
        var span = file.AsSpan();

        // BITMAPFILEHEADER
        span[0] = (byte)'B';
        span[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(span[2..], file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(span[10..], headerSize);
        // BITMAPINFOHEADER
        BinaryPrimitives.WriteInt32LittleEndian(span[14..], 40);
        BinaryPrimitives.WriteInt32LittleEndian(span[18..], width);
        BinaryPrimitives.WriteInt32LittleEndian(span[22..], height); // positive = bottom-up rows
        BinaryPrimitives.WriteInt16LittleEndian(span[26..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[28..], 24);
        BinaryPrimitives.WriteInt32LittleEndian(span[34..], pixelBytes);
        BinaryPrimitives.WriteInt32LittleEndian(span[38..], 11811); // 300 DPI in px/metre
        BinaryPrimitives.WriteInt32LittleEndian(span[42..], 11811);

        for (var y = 0; y < height; y++)
        {
            var src = bgra.Slice(y * width * 4, width * 4);
            var dst = span.Slice(headerSize + (height - 1 - y) * rowSize, width * 3);
            for (var x = 0; x < width; x++)
            {
                var a = src[x * 4 + 3];
                dst[x * 3 + 0] = Composite(src[x * 4 + 0], a);
                dst[x * 3 + 1] = Composite(src[x * 4 + 1], a);
                dst[x * 3 + 2] = Composite(src[x * 4 + 2], a);
            }
        }
        return file;
    }

    private static byte Composite(byte channel, byte alpha) =>
        alpha == 255 ? channel : (byte)((channel * alpha + 255 * (255 - alpha)) / 255);
}
