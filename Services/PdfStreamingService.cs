using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Tokens;

namespace JellyfinBookReader.Services;

/// <summary>
/// Streams pages from PDF files by extracting the images already embedded in each
/// page. It does not rasterise.
///
/// That is a deliberate trade. Rendering a PDF means shipping PDFium, which is
/// per-architecture native code — tens of megabytes per RID, and a hard crash on
/// any Jellyfin host whose RID we failed to include. PdfPig is pure managed and has
/// no dependencies at all on net9.0+.
///
/// The consequence is that scanned books and comics — one image per page, which is
/// the overwhelming majority of PDFs in a book library — stream perfectly, while
/// born-digital text PDFs carry no page image and fall back to download-only.
/// </summary>
public class PdfStreamingService : IBookStreamingService
{
    private readonly ILogger<PdfStreamingService> _logger;

    public PdfStreamingService(ILogger<PdfStreamingService> logger)
    {
        _logger = logger;
    }

    public bool CanStream(string filePath) =>
        Path.GetExtension(filePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public Task<int> GetPageCountAsync(string filePath, CancellationToken ct = default)
    {
        try
        {
            using var document = PdfDocument.Open(filePath);

            // Deliberately the document's own page count, not the number of pages
            // carrying an image: a text PDF is a real book that happens to be
            // download-only, not an empty one.
            return Task.FromResult(document.NumberOfPages);
        }
        catch (Exception ex)
        {
            // The manifest endpoint does not guard this call, so a throw would
            // surface to the client as a 500 rather than an unstreamable book.
            _logger.LogWarning(ex, "Could not read PDF page count: {Path}", filePath);
            return Task.FromResult(0);
        }
    }

    public Task<(Stream? Stream, string? ContentType)> GetPageAsync(
        string filePath, int pageIndex, CancellationToken ct = default)
    {
        try
        {
            using var document = PdfDocument.Open(filePath);

            if (pageIndex < 0 || pageIndex >= document.NumberOfPages)
                return Task.FromResult<(Stream?, string?)>((null, null));

            // PDF pages are numbered from one; every other streaming service here
            // is zero-based and the controller does not translate.
            var page = document.GetPage(pageIndex + 1);

            // Scanned pages often carry a watermark or publisher logo alongside the
            // scan itself, so the page image is the largest one, not the first.
            var image = page.GetImages()
                .OrderByDescending(i => (long)i.WidthInSamples * i.HeightInSamples)
                .FirstOrDefault();

            if (image == null)
            {
                _logger.LogDebug(
                    "PDF page has no embedded image, treating as download-only: {Path} page {Page}",
                    filePath,
                    pageIndex);
                return Task.FromResult<(Stream?, string?)>((null, null));
            }

            return Task.FromResult(Encode(image));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PDF extraction failed: {Path} page {Page}", filePath, pageIndex);
            return Task.FromResult<(Stream?, string?)>((null, null));
        }
    }

    private static (Stream? Stream, string? ContentType) Encode(IPdfImage image)
    {
        // A DCTDecode stream is a complete JPEG file, so it is served verbatim.
        // This is also the only path that works for scanned pages: PdfPig ships no
        // JPEG decoder, so TryGetPng fails on exactly these images.
        if (HasFilter(image, "DCTDecode"))
            return (new MemoryStream(image.RawBytes.ToArray()), "image/jpeg");

        // Everything else — Flate, LZW, CCITT — PdfPig can decode and re-encode.
        if (image.TryGetPng(out var png) && png != null)
            return (new MemoryStream(png), "image/png");

        return (null, null);
    }

    private static bool HasFilter(IPdfImage image, string name)
    {
        if (!image.ImageDictionary.TryGet(NameToken.Filter, out var filter))
            return false;

        return filter switch
        {
            NameToken single => single.Data == name,

            // Filters chain, e.g. [/FlateDecode /DCTDecode] for a JPEG that was
            // additionally compressed.
            ArrayToken chain => chain.Data.OfType<NameToken>().Any(n => n.Data == name),

            _ => false,
        };
    }
}
