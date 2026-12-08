using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JellyfinBookReader.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JellyfinBookReader.Tests.Services;

/// <summary>
/// Covers the cover-extraction chain.
///
/// Before this chain existed, <c>CoverService</c> fell back to EPUB extraction and
/// nothing else, so every CBZ, CBR and PDF in a library showed a blank tile unless
/// Jellyfin's own metadata scan had already found an image. The chain closes that,
/// and the ordering is the part worth pinning down: a comic's cover is simply its
/// first page, but an EPUB's first "page" is a chapter of XHTML, which must never
/// be served as an image.
/// </summary>
public sealed class CoverExtractorChainTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StreamingServiceFactory _factory;

    public CoverExtractorChainTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_coverchain_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _factory = new StreamingServiceFactory(new IBookStreamingService[]
        {
            new CbzStreamingService(NullLogger<CbzStreamingService>.Instance),
            new CbrStreamingService(NullLogger<CbrStreamingService>.Instance),
            new EpubStreamingService(NullLogger<EpubStreamingService>.Instance),
            new PdfStreamingService(NullLogger<PdfStreamingService>.Instance),
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    //  Which extractor claims which format

    [Theory]
    [InlineData("book.epub", true)]
    [InlineData("book.EPUB", true)]
    [InlineData("book.cbz", false)]
    [InlineData("book.pdf", false)]
    public void EpubExtractor_ClaimsOnlyEpub(string fileName, bool expected)
    {
        var extractor = new EpubCoverExtractor(NullLogger<EpubCoverExtractor>.Instance);

        Assert.Equal(expected, extractor.CanExtract(fileName));
    }

    [Theory]
    [InlineData("book.cbz", true)]
    [InlineData("book.CBR", true)]
    [InlineData("book.pdf", true)]
    [InlineData("book.mobi", false)]
    public void FirstPageExtractor_ClaimsThePageImageFormats(string fileName, bool expected)
    {
        Assert.Equal(expected, FirstPageExtractor().CanExtract(fileName));
    }

    [Fact]
    public void FirstPageExtractor_DoesNotClaimEpub()
    {
        // EpubStreamingService streams chapters, so page 0 of an EPUB is a document,
        // not an image. Serving it as a cover would hand the client XHTML under an
        // image content type.
        Assert.False(FirstPageExtractor().CanExtract("book.epub"));
    }

    //  First-page extraction

    [Fact]
    public async Task FirstPageExtractor_ReturnsThePageZeroImage()
    {
        var path = CreateCbz(("001.jpg", new byte[] { 1, 2, 3 }), ("002.jpg", new byte[] { 9 }));

        var (stream, contentType) = await FirstPageExtractor().ExtractAsync(path);

        Assert.NotNull(stream);
        Assert.Equal("image/jpeg", contentType);
        Assert.Equal(new byte[] { 1, 2, 3 }, ReadAll(stream!));
    }

    [Fact]
    public async Task FirstPageExtractor_UsesArchiveOrderNotInsertionOrder()
    {
        // Comic archives are conventionally ordered by filename; a writer that added
        // the back cover first must not change which page is the cover.
        var path = CreateCbz(("002.jpg", new byte[] { 9 }), ("001.jpg", new byte[] { 1 }));

        var (stream, _) = await FirstPageExtractor().ExtractAsync(path);

        Assert.Equal(new byte[] { 1 }, ReadAll(stream!));
    }

    [Fact]
    public async Task FirstPageExtractor_CarriesThePagesOwnContentType()
    {
        var path = CreateCbz(("001.png", new byte[] { 1 }));

        var (_, contentType) = await FirstPageExtractor().ExtractAsync(path);

        Assert.Equal("image/png", contentType);
    }

    [Fact]
    public async Task FirstPageExtractor_ReturnsNothingForAnArchiveWithNoImages()
    {
        var path = CreateCbz(("readme.txt", new byte[] { 1 }));

        var (stream, contentType) = await FirstPageExtractor().ExtractAsync(path);

        Assert.Null(stream);
        Assert.Null(contentType);
    }

    [Fact]
    public async Task FirstPageExtractor_ExtractsAScannedPdfsFirstPageAsItsCover()
    {
        // The chain claimed .pdf before PdfStreamingService existed, so this is the
        // test that distinguishes "claims the format" from "actually produces one".
        var path = CreateScannedPdf(PdfFixtures.RedJpeg, PdfFixtures.GreenJpeg);

        var (stream, contentType) = await FirstPageExtractor().ExtractAsync(path);

        Assert.Equal("image/jpeg", contentType);
        Assert.Equal(PdfFixtures.RedJpeg, ReadAll(stream!));
    }

    [Fact]
    public async Task FirstPageExtractor_ReturnsNothingForATextPdf()
    {
        // Falls back to a blank tile rather than serving a page of nothing.
        var path = CreateTextPdf();

        var (stream, contentType) = await FirstPageExtractor().ExtractAsync(path);

        Assert.Null(stream);
        Assert.Null(contentType);
    }

    [Fact]
    public async Task CoverService_ExtractsAPdfCover()
    {
        var item = BookWith(CreateScannedPdf(PdfFixtures.BlueJpeg));

        var (stream, _) = await Service().GetCoverAsync(item);

        Assert.Equal(PdfFixtures.BlueJpeg, ReadAll(stream!));
    }

    [Fact]
    public async Task FirstPageExtractor_ReturnsNothingForACorruptArchive()
    {
        // A truncated download must produce a missing cover, not a 500.
        var path = Path.Combine(_tempDir, "corrupt.cbz");
        File.WriteAllBytes(path, new byte[] { 0x00, 0x01, 0x02 });

        var (stream, _) = await FirstPageExtractor().ExtractAsync(path);

        Assert.Null(stream);
    }

    [Fact]
    public async Task FirstPageExtractor_ReturnsNothingWhenNoServiceHandlesTheFile()
    {
        // Guards the case where CanExtract and the factory disagree, which is how a
        // newly declared format would silently throw instead of degrading.
        var path = Path.Combine(_tempDir, "book.mobi");
        File.WriteAllBytes(path, new byte[] { 1 });

        var (stream, _) = await FirstPageExtractor().ExtractAsync(path);

        Assert.Null(stream);
    }

    //  CoverService orchestration

    [Fact]
    public async Task CoverService_PrefersJellyfinsOwnImageOverExtraction()
    {
        // A cover downloaded by a metadata provider is higher quality than page 0
        // and is what the rest of the Jellyfin UI already shows.
        var cached = Path.Combine(_tempDir, "cached.png");
        File.WriteAllBytes(cached, new byte[] { 7, 7, 7 });

        var item = BookWith(CreateCbz(("001.jpg", new byte[] { 1 })), primaryImage: cached);

        var (stream, contentType) = await Service().GetCoverAsync(item);

        Assert.Equal("image/png", contentType);
        Assert.Equal(new byte[] { 7, 7, 7 }, ReadAll(stream!));
    }

    [Fact]
    public async Task CoverService_IgnoresAnImageRecordWhoseFileIsGone()
    {
        // Jellyfin keeps the row after the cached file is pruned, so a stale record
        // must fall through to extraction rather than 404 the endpoint.
        var item = BookWith(
            CreateCbz(("001.jpg", new byte[] { 1, 2, 3 })),
            primaryImage: Path.Combine(_tempDir, "pruned.png"));

        var (stream, _) = await Service().GetCoverAsync(item);

        Assert.Equal(new byte[] { 1, 2, 3 }, ReadAll(stream!));
    }

    [Fact]
    public async Task CoverService_ExtractsComicCoversThatPreviouslyReturnedNothing()
    {
        // The headline gap: CBZ/CBR/PDF had no extraction path at all.
        var item = BookWith(CreateCbz(("001.jpg", new byte[] { 4, 5 })));

        var (stream, contentType) = await Service().GetCoverAsync(item);

        Assert.NotNull(stream);
        Assert.Equal("image/jpeg", contentType);
    }

    [Fact]
    public async Task CoverService_StillExtractsEpubCovers()
    {
        var item = BookWith(CreateEpubWithCover(new byte[] { 8, 8 }));

        var (stream, contentType) = await Service().GetCoverAsync(item);

        Assert.Equal("image/jpeg", contentType);
        Assert.Equal(new byte[] { 8, 8 }, ReadAll(stream!));
    }

    [Fact]
    public async Task CoverService_ReturnsNothingForAFormatNoExtractorClaims()
    {
        var path = Path.Combine(_tempDir, "book.mobi");
        File.WriteAllBytes(path, new byte[] { 1 });

        var (stream, contentType) = await Service().GetCoverAsync(BookWith(path));

        Assert.Null(stream);
        Assert.Null(contentType);
    }

    [Fact]
    public async Task CoverService_ReturnsNothingForAnItemWithNoFile()
    {
        // A library entry can outlive its file; this must not throw.
        var (stream, _) = await Service().GetCoverAsync(BookWith(null));

        Assert.Null(stream);
    }

    [Fact]
    public async Task CoverService_FallsThroughWhenTheClaimingExtractorFindsNothing()
    {
        // An EPUB that declares no cover should end as "no cover", not as an
        // exception and not as a chapter of XHTML.
        var item = BookWith(CreateEpubWithoutCover());

        var (stream, contentType) = await Service().GetCoverAsync(item);

        Assert.Null(stream);
        Assert.Null(contentType);
    }

    //  Helpers

    private ICoverExtractor FirstPageExtractor() =>
        new FirstPageCoverExtractor(_factory, NullLogger<FirstPageCoverExtractor>.Instance);

    private CoverService Service() =>
        new(
            new ICoverExtractor[]
            {
                new EpubCoverExtractor(NullLogger<EpubCoverExtractor>.Instance),
                FirstPageExtractor(),
            },
            NullLogger<CoverService>.Instance);

    private static byte[] ReadAll(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static Book BookWith(string? path, string? primaryImage = null)
    {
        var book = new Book { Id = Guid.NewGuid(), Name = "Test", Path = path! };
        book.SortName = book.Name;

        if (primaryImage != null)
        {
            book.ImageInfos = new[]
            {
                new ItemImageInfo { Path = primaryImage, Type = ImageType.Primary },
            };
        }

        return book;
    }

    private string CreateScannedPdf(params byte[][] pageImages) =>
        PdfFixtures.WriteScannedPdf(_tempDir, pageImages);

    private string CreateTextPdf() =>
        PdfFixtures.WriteTextPdf(_tempDir);

    private string CreateCbz(params (string Name, byte[] Content)[] entries)
    {
        var path = Path.Combine(_tempDir, $"comic_{Guid.NewGuid():N}.cbz");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        foreach (var (name, content) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(content, 0, content.Length);
        }

        return path;
    }

    private string CreateEpubWithCover(byte[] image)
    {
        var path = Path.Combine(_tempDir, $"book_{Guid.NewGuid():N}.epub");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        Write(zip, "META-INF/container.xml", """
            <?xml version="1.0"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);

        Write(zip, "OEBPS/content.opf", """
            <?xml version="1.0"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata><meta name="cover" content="cover-img"/></metadata>
              <manifest>
                <item id="cover-img" href="cover.jpg" media-type="image/jpeg"/>
              </manifest>
            </package>
            """);

        using var entry = zip.CreateEntry("OEBPS/cover.jpg").Open();
        entry.Write(image, 0, image.Length);

        return path;
    }

    private string CreateEpubWithoutCover()
    {
        var path = Path.Combine(_tempDir, $"nocover_{Guid.NewGuid():N}.epub");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        Write(zip, "META-INF/container.xml", """
            <?xml version="1.0"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);

        Write(zip, "content.opf", """
            <?xml version="1.0"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata/>
              <manifest>
                <item id="ch1" href="ch1.xhtml" media-type="application/xhtml+xml"/>
              </manifest>
            </package>
            """);

        Write(zip, "ch1.xhtml", "<html><body>chapter</body></html>");

        return path;
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var stream = zip.CreateEntry(name).Open();
        using var writer = new StreamWriter(stream);
        writer.Write(content);
    }
}
