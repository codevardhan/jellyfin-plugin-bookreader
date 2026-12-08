using System;
using System.IO;
using JellyfinBookReader.Dto;
using JellyfinBookReader.Services;
using MediaBrowser.Controller.Entities;
using Xunit;

namespace JellyfinBookReader.Tests.Services;

[Collection(FakeLibrary.CollectionName)]
public class BookMapperTests : IDisposable
{
    private readonly FakeLibrary _library = new();

    public void Dispose() => _library.Dispose();

    [Fact]
    public void ToDto_CopiesCoreMetadata()
    {
        var root = _library.AddLibraryRoot("Books");
        var author = _library.AddFolder("Ursula K. Le Guin", root);
        var book = _library.AddBook(
            "A Wizard of Earthsea",
            author,
            genres: new[] { "Fantasy", "Young Adult" },
            studios: new[] { "Parnassus Press" },
            year: 1968,
            sortName: "Wizard of Earthsea, A");
        book.Overview = "A boy goes to wizard school.";

        var dto = BookMapper.ToDto(book);

        Assert.Equal(book.Id, dto.Id);
        Assert.Equal("A Wizard of Earthsea", dto.Title);
        Assert.Equal("Wizard of Earthsea, A", dto.SortTitle);
        Assert.Equal(new[] { "Fantasy", "Young Adult" }, dto.Genres);
        Assert.Equal("A boy goes to wizard school.", dto.Description);
        Assert.Equal("Parnassus Press", dto.Publisher);
        Assert.Equal(1968, dto.PublishedYear);
        Assert.Equal(book.DateCreated, dto.DateAdded);
    }

    [Theory]
    [InlineData(".epub", "epub")]
    [InlineData(".cbz", "cbz")]
    [InlineData(".cbr", "cbr")]
    [InlineData(".pdf", "pdf")]
    public void ToDto_DerivesFormatFromExtension(string extension, string expected)
    {
        var book = _library.AddBook("Book", extension: extension);

        Assert.Equal(expected, BookMapper.ToDto(book).Format);
    }

    [Fact]
    public void ToDto_LowercasesFormat()
    {
        var book = _library.AddBook("Shouty", extension: ".EPUB");

        Assert.Equal("epub", BookMapper.ToDto(book).Format);
    }

    [Fact]
    public void ToDto_ReadsFileSizeFromDisk()
    {
        var book = _library.AddBook("Sized", sizeBytes: 2048);

        Assert.Equal(2048, BookMapper.ToDto(book).FileSize);
    }

    [Fact]
    public void ToDto_ReportsZeroSize_WhenFileIsMissing()
    {
        var book = _library.AddBook("Vanished");
        File.Delete(book.Path);

        // A file can disappear between a library scan and a request; that must
        // surface as an unknown size rather than throwing out of the mapper.
        Assert.Equal(0, BookMapper.ToDto(book).FileSize);
    }

    [Fact]
    public void ToDto_ReportsZeroSizeAndEmptyFormat_WhenPathIsNull()
    {
        var book = _library.AddBook("Pathless");
        book.Path = null;

        var dto = BookMapper.ToDto(book);

        Assert.Equal(0, dto.FileSize);
        Assert.Equal(string.Empty, dto.Format);
    }

    [Fact]
    public void ToDto_BuildsCoverUrlFromItemId()
    {
        var book = _library.AddBook("Covered");

        Assert.Equal($"/api/BookReader/books/{book.Id}/cover", BookMapper.ToDto(book).CoverUrl);
    }

    [Fact]
    public void ToDto_ResolvesLibraryId_FromDirectParentRoot()
    {
        var root = _library.AddLibraryRoot("Books");
        var book = _library.AddBook("Flat", root);

        Assert.Equal(root.Id, BookMapper.ToDto(book).LibraryId);
    }

    [Fact]
    public void ToDto_ResolvesLibraryId_ByWalkingToTopmostAncestor()
    {
        var root = _library.AddLibraryRoot("Books");
        var author = _library.AddFolder("Terry Pratchett", root);
        var series = _library.AddFolder("Discworld", author);
        var book = _library.AddBook("Mort", series);

        // Three levels deep: the mapper must keep climbing past the intermediate
        // folders and stop at the only ancestor whose own parent is null.
        Assert.Equal(root.Id, BookMapper.ToDto(book).LibraryId);
    }

    [Fact]
    public void ToDto_LeavesLibraryIdNull_WhenItemHasNoParent()
    {
        var book = _library.AddBook("Orphan");

        Assert.Null(BookMapper.ToDto(book).LibraryId);
    }

    [Fact]
    public void ToDto_UsesParentFolderAsAuthor_WhenParentIsNotALibraryRoot()
    {
        var root = _library.AddLibraryRoot("Books");
        var author = _library.AddFolder("Ted Chiang", root);
        var book = _library.AddBook("Exhalation", author, studios: new[] { "Knopf" });

        // Jellyfin's recommended layout is Author/Title, so the parent folder name
        // wins over Studios when there is a grandparent to prove it is not the root.
        Assert.Equal(new[] { "Ted Chiang" }, BookMapper.ToDto(book).Authors);
    }

    [Fact]
    public void ToDto_FallsBackToStudios_WhenParentIsTheLibraryRoot()
    {
        var root = _library.AddLibraryRoot("Books");
        var book = _library.AddBook("Loose", root, studios: new[] { "Tor" });

        // The parent here is the library root itself; using "Books" as the author
        // would be wrong, so Studios is the better signal.
        Assert.Equal(new[] { "Tor" }, BookMapper.ToDto(book).Authors);
    }

    [Fact]
    public void ToDto_ReturnsNoAuthors_WhenNeitherParentNorStudiosHelp()
    {
        var book = _library.AddBook("Anonymous");

        Assert.Empty(BookMapper.ToDto(book).Authors);
    }

    [Fact]
    public void ToDto_ToleratesNullCollections()
    {
        var book = _library.AddBook("Sparse");
        book.Genres = null!;
        book.Studios = null!;

        var dto = BookMapper.ToDto(book);

        Assert.Empty(dto.Genres);
        Assert.Null(dto.Publisher);
    }

    [Fact]
    public void ToDto_AttachesProgress_WhenSupplied()
    {
        var book = _library.AddBook("Tracked");
        var progress = new ProgressDto { CurrentPage = 42, Percentage = 50 };

        Assert.Same(progress, BookMapper.ToDto(book, progress).Progress);
    }

    [Fact]
    public void ToDto_LeavesProgressNull_WhenNotSupplied()
    {
        var book = _library.AddBook("Untracked");

        Assert.Null(BookMapper.ToDto(book).Progress);
    }
}
