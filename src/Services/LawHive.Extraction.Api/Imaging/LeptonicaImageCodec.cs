using LawHive.Extraction.Api.Ocr;
using Tesseract;

namespace LawHive.Extraction.Api.Imaging;

/// <summary>Image conversions using Leptonica (bundled with the Tesseract package).</summary>
public sealed class LeptonicaImageCodec : IImageCodec
{
    public byte[] EnsureModelCompatible(byte[] image)
    {
        if (image is [0x89, 0x50, 0x4E, 0x47, ..] or [0xFF, 0xD8, ..]) return image;
        using var pix = Pix.LoadFromMemory(image);
        return SavePng(pix);
    }

    public IReadOnlyList<byte[]> SplitTiff(byte[] tiff)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lawhive-{Guid.NewGuid():N}.tif");
        File.WriteAllBytes(path, tiff);
        try
        {
            using var pages = PixArray.LoadMultiPageTiffFromFile(path);
            var result = new List<byte[]>(pages.Count);
            foreach (var pix in pages)
            {
                using (pix) result.Add(SavePng(pix));
            }
            return result;
        }
        finally
        {
            TryDelete(path);
        }
    }

    private static byte[] SavePng(Pix pix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lawhive-{Guid.NewGuid():N}.png");
        try
        {
            pix.Save(path, ImageFormat.Png);
            return File.ReadAllBytes(path);
        }
        finally
        {
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { /* best effort */ }
    }
}
