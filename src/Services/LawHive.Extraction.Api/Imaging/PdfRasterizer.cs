using Docnet.Core;
using Docnet.Core.Models;
using Docnet.Core.Readers;

namespace LawHive.Extraction.Api.Imaging;

public interface IPdfRasterizer
{
    IRasterizedPdf Open(byte[] pdf, int dpi);
}

public interface IRasterizedPdf : IDisposable
{
    int PageCount { get; }
    /// <summary>Renders a zero-based page to an image Leptonica/Tesseract can load.</summary>
    byte[] RenderPage(int pageIndex);
}

/// <summary>PDFium (via Docnet) renderer. PDFium is not thread-safe, so all calls are serialised.</summary>
public sealed class DocnetPdfRasterizer : IPdfRasterizer
{
    internal static readonly Lock PdfiumLock = new();

    public IRasterizedPdf Open(byte[] pdf, int dpi)
    {
        lock (PdfiumLock)
        {
            var reader = DocLib.Instance.GetDocReader(pdf, new PageDimensions(dpi / 72.0));
            return new DocnetRasterizedPdf(reader);
        }
    }

    private sealed class DocnetRasterizedPdf(IDocReader reader) : IRasterizedPdf
    {
        public int PageCount
        {
            get { lock (PdfiumLock) return reader.GetPageCount(); }
        }

        public byte[] RenderPage(int pageIndex)
        {
            lock (PdfiumLock)
            {
                using var page = reader.GetPageReader(pageIndex);
                var raw = page.GetImage();
                return BmpWriter.FromBgra(raw, page.GetPageWidth(), page.GetPageHeight());
            }
        }

        public void Dispose()
        {
            lock (PdfiumLock) reader.Dispose();
        }
    }
}
