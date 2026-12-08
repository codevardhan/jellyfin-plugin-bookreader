using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JellyfinBookReader.Services;
using Microsoft.Extensions.Logging.Abstractions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace JellyfinBookReader.Tests.Services;

/// <summary>
/// Covers PDF page streaming, which pulls the images already embedded in a page
/// rather than rasterising it.
///
/// That distinction is the whole contract: a scanned book or comic is one JPEG per
/// page and streams perfectly, while a born-digital text PDF carries no page image
/// and must fall back to download-only. Tests assert both halves, because silently
/// returning an empty page for the text case would look identical to a bug.
/// </summary>
public sealed class PdfStreamingServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PdfStreamingService _service =
        new(NullLogger<PdfStreamingService>.Instance);

    public PdfStreamingServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_pdf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    //  Claim boundary

    [Theory]
    [InlineData("book.pdf")]
    [InlineData("book.PDF")]
    [InlineData("/a/b/Some Book.Pdf")]
    public void CanStream_ClaimsPdf(string fileName) =>
        Assert.True(_service.CanStream(fileName));

    [Theory]
    [InlineData("book.epub")]
    [InlineData("book.cbz")]
    [InlineData("book.cbr")]
    [InlineData("book.txt")]
    [InlineData("book.pdfx")]
    [InlineData("pdf")]
    public void CanStream_RejectsEverythingElse(string fileName) =>
        Assert.False(_service.CanStream(fileName));

    //  Page count

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task GetPageCount_ReportsThePdfsOwnPageCount(int pages)
    {
        var path = CreateScannedPdf(Enumerable.Repeat(PdfFixtures.RedJpeg, pages).ToArray());

        Assert.Equal(pages, await _service.GetPageCountAsync(path));
    }

    [Fact]
    public async Task GetPageCount_CountsTextPagesToo()
    {
        // A text PDF is still paginated; it just has no page image. Reporting zero
        // here would make the manifest claim an empty book rather than a
        // download-only one.
        var path = CreateTextPdf(pages: 4);

        Assert.Equal(4, await _service.GetPageCountAsync(path));
    }

    [Fact]
    public async Task GetPageCount_ReturnsZeroForAFileThatIsNotAPdf()
    {
        // Reached via the manifest endpoint, which does not guard the call — a throw
        // here would surface to the client as a 500 rather than an empty manifest.
        var path = Path.Combine(_tempDir, "broken.pdf");
        File.WriteAllText(path, "this is not a PDF");

        Assert.Equal(0, await _service.GetPageCountAsync(path));
    }

    [Fact]
    public async Task GetPageCount_ReturnsZeroForAMissingFile()
    {
        var path = Path.Combine(_tempDir, "gone.pdf");

        Assert.Equal(0, await _service.GetPageCountAsync(path));
    }

    //  Page extraction

    [Fact]
    public async Task GetPage_ReturnsTheEmbeddedImageForThatPage()
    {
        var path = CreateScannedPdf(PdfFixtures.RedJpeg, PdfFixtures.GreenJpeg, PdfFixtures.BlueJpeg);

        var (stream, contentType) = await _service.GetPageAsync(path, 1);

        Assert.NotNull(stream);
        Assert.Equal("image/jpeg", contentType);
        Assert.Equal(PdfFixtures.GreenJpeg, ReadAll(stream!));
    }

    [Fact]
    public async Task GetPage_IsZeroBasedOverAOneBasedFormat()
    {
        // PDF numbers its pages from one; every other streaming service in the
        // plugin is zero-based, and the controller does not translate.
        var path = CreateScannedPdf(PdfFixtures.RedJpeg, PdfFixtures.GreenJpeg, PdfFixtures.BlueJpeg);

        var (first, _) = await _service.GetPageAsync(path, 0);
        var (last, _) = await _service.GetPageAsync(path, 2);

        Assert.Equal(PdfFixtures.RedJpeg, ReadAll(first!));
        Assert.Equal(PdfFixtures.BlueJpeg, ReadAll(last!));
    }

    [Fact]
    public async Task GetPage_ReturnsAStreamPositionedAtTheStart()
    {
        // The controller hands the stream straight to File(); a non-zero position
        // would truncate the response rather than fail it.
        var path = CreateScannedPdf(PdfFixtures.RedJpeg);

        var (stream, _) = await _service.GetPageAsync(path, 0);

        Assert.Equal(0, stream!.Position);
    }

    [Fact]
    public async Task GetPage_PrefersTheLargestImageOnThePage()
    {
        // Scanned books routinely carry a small watermark or logo alongside the
        // page scan. Taking the first image in content order would serve that.
        var path = Path.Combine(_tempDir, "watermarked.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.AddJpeg(PdfFixtures.RedJpeg, new PdfRectangle(0, 0, 20, 20));    // the logo
        page.AddJpeg(PdfFixtures.ScanJpeg, new PdfRectangle(0, 0, 500, 700)); // the scan
        File.WriteAllBytes(path, builder.Build());

        var (stream, _) = await _service.GetPageAsync(path, 0);

        Assert.Equal(PdfFixtures.ScanJpeg, ReadAll(stream!));
    }

    [Fact]
    public async Task GetPage_PicksTheScanEvenWhenTheLogoIsDrawnLast()
    {
        // The reverse content order of the test above: selection must be by sample
        // count, not by position in the content stream.
        var path = Path.Combine(_tempDir, "watermarked-last.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.AddJpeg(PdfFixtures.ScanJpeg, new PdfRectangle(0, 0, 500, 700));
        page.AddJpeg(PdfFixtures.RedJpeg, new PdfRectangle(0, 0, 20, 20));
        File.WriteAllBytes(path, builder.Build());

        var (stream, _) = await _service.GetPageAsync(path, 0);

        Assert.Equal(PdfFixtures.ScanJpeg, ReadAll(stream!));
    }

    //  Formats without a page image

    [Fact]
    public async Task GetPage_ReturnsNothingForATextPdf()
    {
        // The documented limitation: no rasteriser ships with the plugin, so a
        // born-digital PDF is download-only. The controller turns this into a 404.
        var path = CreateTextPdf(pages: 2);

        var (stream, contentType) = await _service.GetPageAsync(path, 0);

        Assert.Null(stream);
        Assert.Null(contentType);
    }

    //  Bounds and damage

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public async Task GetPage_ReturnsNothingForAnOutOfRangePage(int pageIndex)
    {
        var path = CreateScannedPdf(PdfFixtures.RedJpeg, PdfFixtures.GreenJpeg, PdfFixtures.BlueJpeg);

        var (stream, _) = await _service.GetPageAsync(path, pageIndex);

        Assert.Null(stream);
    }

    [Fact]
    public async Task GetPage_DegradesRatherThanThrowingOnACorruptFile()
    {
        var path = Path.Combine(_tempDir, "corrupt.pdf");
        File.WriteAllBytes(path, new byte[] { 0x25, 0x50, 0x44, 0x46, 0x00, 0x01 });

        var (stream, contentType) = await _service.GetPageAsync(path, 0);

        Assert.Null(stream);
        Assert.Null(contentType);
    }

    [Fact]
    public async Task GetPage_DegradesRatherThanThrowingOnAMissingFile()
    {
        var (stream, _) = await _service.GetPageAsync(
            Path.Combine(_tempDir, "gone.pdf"), 0);

        Assert.Null(stream);
    }

    //  Helpers

    private string CreateScannedPdf(params byte[][] pageImages) =>
        PdfFixtures.WriteScannedPdf(_tempDir, pageImages);

    private string CreateTextPdf(int pages) =>
        PdfFixtures.WriteTextPdf(_tempDir, pages);

    private static byte[] ReadAll(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
