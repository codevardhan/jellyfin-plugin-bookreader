using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using JellyfinBookReader.Dto;
using JellyfinBookReader.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace JellyfinBookReader.Tests.Services;

/// <summary>
/// Covers the filter / sort / paginate pipeline of <see cref="BookService.QueryBooks"/>
/// plus the two aggregate endpoints that share its scoping rules.
/// </summary>
[Collection(FakeLibrary.CollectionName)]
public class BookServiceQueryTests : IDisposable
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 100;

    private readonly FakeLibrary _library = new();
    private readonly BookService _service;
    private readonly Dictionary<Guid, ProgressDto> _progress = new();
    private readonly Guid _userId = Guid.NewGuid();

    public BookServiceQueryTests()
    {
        _service = new BookService(
            _library.LibraryManager.Object,
            _library.UserManager.Object,
            NullLogger<BookService>.Instance);
    }

    public void Dispose() => _library.Dispose();

    private ProgressDto? Lookup(Guid id) => _progress.TryGetValue(id, out var p) ? p : null;

    private PagedResult<BookDto> Query(BookQueryParams query) =>
        _service.QueryBooks(query, _userId, Lookup, DefaultPageSize, MaxPageSize);

    private static BookQueryParams Params() => new();

    //  Filtering

    [Fact]
    public void Search_MatchesTitleCaseInsensitively()
    {
        _library.AddBook("Dune");
        _library.AddBook("Neuromancer");

        var result = Query(new BookQueryParams { Search = "dUnE" });

        Assert.Equal("Dune", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Search_MatchesPartialTitle()
    {
        _library.AddBook("The Dispossessed");
        _library.AddBook("Neuromancer");

        var result = Query(new BookQueryParams { Search = "possess" });

        Assert.Equal("The Dispossessed", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Search_AlsoMatchesAuthorName()
    {
        var root = _library.AddLibraryRoot("Books");
        var chiang = _library.AddFolder("Ted Chiang", root);
        _library.AddBook("Exhalation", chiang);
        _library.AddBook("Unrelated", _library.AddFolder("Someone Else", root));

        var result = Query(new BookQueryParams { Search = "chiang" });

        Assert.Equal("Exhalation", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Search_IgnoresSurroundingWhitespace()
    {
        _library.AddBook("Dune");

        Assert.Single(Query(new BookQueryParams { Search = "  Dune  " }).Items);
    }

    [Fact]
    public void Search_IsSkipped_WhenBlank()
    {
        _library.AddBook("Dune");
        _library.AddBook("Neuromancer");

        Assert.Equal(2, Query(new BookQueryParams { Search = "   " }).TotalCount);
    }

    [Fact]
    public void Author_MatchesExactlyAndCaseInsensitively()
    {
        var root = _library.AddLibraryRoot("Books");
        _library.AddBook("Exhalation", _library.AddFolder("Ted Chiang", root));
        _library.AddBook("Stories", _library.AddFolder("Ted Chiang Jr", root));

        var result = Query(new BookQueryParams { Author = "ted chiang" });

        // Exact match only: "Ted Chiang Jr" is a different author, so a
        // substring match here would be wrong.
        Assert.Equal("Exhalation", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Genre_FiltersOnGenreList()
    {
        _library.AddBook("Dune", genres: new[] { "Science Fiction", "Adventure" });
        _library.AddBook("Hogfather", genres: new[] { "Fantasy" });

        var result = Query(new BookQueryParams { Genre = "adventure" });

        Assert.Equal("Dune", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Genre_ExcludesBooksWithNoGenres()
    {
        _library.AddBook("Untagged");

        Assert.Empty(Query(new BookQueryParams { Genre = "Fantasy" }).Items);
    }

    [Theory]
    [InlineData("epub")]
    [InlineData(".epub")]
    [InlineData("EPUB")]
    public void Format_FilterAcceptsLeadingDotAndAnyCase(string format)
    {
        _library.AddBook("Ebook", extension: ".epub");
        _library.AddBook("Comic", extension: ".cbz");

        var result = Query(new BookQueryParams { Format = format });

        Assert.Equal("Ebook", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void LibraryId_MatchesDirectParent()
    {
        var fiction = _library.AddLibraryRoot("Fiction");
        var comics = _library.AddLibraryRoot("Comics");
        _library.AddBook("Dune", fiction);
        _library.AddBook("Watchmen", comics);

        var result = Query(new BookQueryParams { LibraryId = comics.Id });

        Assert.Equal("Watchmen", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void LibraryId_MatchesThroughNestedFolders()
    {
        var root = _library.AddLibraryRoot("Fiction");
        var author = _library.AddFolder("Frank Herbert", root);
        var series = _library.AddFolder("Dune Chronicles", author);
        _library.AddBook("Dune", series);

        // The filter has to climb the whole chain, not just check the direct parent.
        Assert.Single(Query(new BookQueryParams { LibraryId = root.Id }).Items);
    }

    [Fact]
    public void LibraryId_MatchesIntermediateFolderToo()
    {
        var root = _library.AddLibraryRoot("Fiction");
        var author = _library.AddFolder("Frank Herbert", root);
        _library.AddBook("Dune", author);

        Assert.Single(Query(new BookQueryParams { LibraryId = author.Id }).Items);
    }

    [Fact]
    public void LibraryId_ExcludesParentlessBooks()
    {
        _library.AddBook("Orphan");

        Assert.Empty(Query(new BookQueryParams { LibraryId = Guid.NewGuid() }).Items);
    }

    [Fact]
    public void Status_Reading_ReturnsOnlyStartedButUnfinishedBooks()
    {
        var reading = _library.AddBook("Reading");
        var finished = _library.AddBook("Finished");
        _library.AddBook("Unread");

        _progress[reading.Id] = new ProgressDto { Percentage = 30, IsFinished = false };
        _progress[finished.Id] = new ProgressDto { Percentage = 100, IsFinished = true };

        var result = Query(new BookQueryParams { Status = "reading" });

        Assert.Equal("Reading", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Status_Finished_ReturnsOnlyCompletedBooks()
    {
        var reading = _library.AddBook("Reading");
        var finished = _library.AddBook("Finished");
        _library.AddBook("Unread");

        _progress[reading.Id] = new ProgressDto { Percentage = 30 };
        _progress[finished.Id] = new ProgressDto { Percentage = 100, IsFinished = true };

        var result = Query(new BookQueryParams { Status = "finished" });

        Assert.Equal("Finished", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Status_Unread_ReturnsOnlyBooksWithNoProgressRow()
    {
        var reading = _library.AddBook("Reading");
        _library.AddBook("Unread");

        _progress[reading.Id] = new ProgressDto { Percentage = 30 };

        var result = Query(new BookQueryParams { Status = "unread" });

        Assert.Equal("Unread", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void Status_IsCaseInsensitive()
    {
        var finished = _library.AddBook("Finished");
        _progress[finished.Id] = new ProgressDto { IsFinished = true };

        Assert.Single(Query(new BookQueryParams { Status = "FINISHED" }).Items);
    }

    [Fact]
    public void Status_UnrecognisedValue_FiltersNothingOut()
    {
        _library.AddBook("A");
        _library.AddBook("B");

        // An unknown status must not silently empty the library.
        Assert.Equal(2, Query(new BookQueryParams { Status = "banana" }).TotalCount);
    }

    [Fact]
    public void Filters_Combine()
    {
        var root = _library.AddLibraryRoot("Books");
        var herbert = _library.AddFolder("Frank Herbert", root);
        _library.AddBook("Dune", herbert, genres: new[] { "Science Fiction" });
        _library.AddBook("Dune Messiah", herbert, extension: ".pdf", genres: new[] { "Science Fiction" });
        _library.AddBook("Hogfather", _library.AddFolder("Terry Pratchett", root), genres: new[] { "Fantasy" });

        var result = Query(new BookQueryParams
        {
            Author = "Frank Herbert",
            Genre = "Science Fiction",
            Format = "epub",
        });

        Assert.Equal("Dune", Assert.Single(result.Items).Title);
    }

    //  Sorting

    [Fact]
    public void Sort_DefaultsToTitleAscending()
    {
        _library.AddBook("Charlie");
        _library.AddBook("Alpha");
        _library.AddBook("Bravo");

        var titles = Query(Params()).Items.Select(b => b.Title).ToArray();

        Assert.Equal(new[] { "Alpha", "Bravo", "Charlie" }, titles);
    }

    [Fact]
    public void Sort_TitleDescending()
    {
        _library.AddBook("Alpha");
        _library.AddBook("Charlie");
        _library.AddBook("Bravo");

        var titles = Query(new BookQueryParams { SortOrder = "desc" }).Items.Select(b => b.Title);

        Assert.Equal(new[] { "Charlie", "Bravo", "Alpha" }, titles);
    }

    [Fact]
    public void Sort_UsesSortNameRatherThanTitle()
    {
        _library.AddBook("The Hobbit", sortName: "Hobbit, The");
        _library.AddBook("Alpha", sortName: "Zulu");

        var titles = Query(Params()).Items.Select(b => b.Title);

        // "Alpha" sorts last because its sort name is "Zulu".
        Assert.Equal(new[] { "The Hobbit", "Alpha" }, titles);
    }

    [Fact]
    public void Sort_ByAuthor()
    {
        var root = _library.AddLibraryRoot("Books");
        _library.AddBook("Zebra Book", _library.AddFolder("Adams", root));
        _library.AddBook("Alpha Book", _library.AddFolder("Zelazny", root));

        var titles = Query(new BookQueryParams { Sort = "author" }).Items.Select(b => b.Title);

        Assert.Equal(new[] { "Zebra Book", "Alpha Book" }, titles);
    }

    [Fact]
    public void Sort_ByAuthorDescending()
    {
        var root = _library.AddLibraryRoot("Books");
        _library.AddBook("Zebra Book", _library.AddFolder("Adams", root));
        _library.AddBook("Alpha Book", _library.AddFolder("Zelazny", root));

        var titles = Query(new BookQueryParams { Sort = "author", SortOrder = "desc" })
            .Items.Select(b => b.Title);

        Assert.Equal(new[] { "Alpha Book", "Zebra Book" }, titles);
    }

    [Fact]
    public void Sort_ByDateAddedDescending_PutsNewestFirst()
    {
        _library.AddBook("Old", dateAdded: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _library.AddBook("New", dateAdded: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _library.AddBook("Middle", dateAdded: new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var titles = Query(new BookQueryParams { Sort = "dateAdded", SortOrder = "desc" })
            .Items.Select(b => b.Title);

        Assert.Equal(new[] { "New", "Middle", "Old" }, titles);
    }

    [Fact]
    public void Sort_ByDateAddedAscending_PutsOldestFirst()
    {
        _library.AddBook("Old", dateAdded: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _library.AddBook("New", dateAdded: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var titles = Query(new BookQueryParams { Sort = "dateadded" }).Items.Select(b => b.Title);

        Assert.Equal(new[] { "Old", "New" }, titles);
    }

    [Fact]
    public void Sort_ByLastRead_TreatsNeverReadAsOldest()
    {
        var recent = _library.AddBook("Recent");
        var older = _library.AddBook("Older");
        _library.AddBook("Never");

        _progress[recent.Id] = new ProgressDto
        { LastReadAt = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc) };
        _progress[older.Id] = new ProgressDto
        { LastReadAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

        var titles = Query(new BookQueryParams { Sort = "lastRead", SortOrder = "desc" })
            .Items.Select(b => b.Title);

        // Books that were never opened fall to the bottom of a "recently read" list.
        Assert.Equal(new[] { "Recent", "Older", "Never" }, titles);
    }

    [Fact]
    public void Sort_ByProgressDescending_PutsUnreadLast()
    {
        var half = _library.AddBook("Half");
        var done = _library.AddBook("Done");
        _library.AddBook("Untouched");

        _progress[half.Id] = new ProgressDto { Percentage = 50 };
        _progress[done.Id] = new ProgressDto { Percentage = 100 };

        var titles = Query(new BookQueryParams { Sort = "progress", SortOrder = "desc" })
            .Items.Select(b => b.Title);

        Assert.Equal(new[] { "Done", "Half", "Untouched" }, titles);
    }

    [Fact]
    public void Sort_ByProgressAscending_AlsoPutsUnreadLast()
    {
        var half = _library.AddBook("Half");
        var barely = _library.AddBook("Barely");
        _library.AddBook("Untouched");

        _progress[half.Id] = new ProgressDto { Percentage = 50 };
        _progress[barely.Id] = new ProgressDto { Percentage = 5 };

        var titles = Query(new BookQueryParams { Sort = "progress" }).Items.Select(b => b.Title);

        // Deliberate: ascending-by-progress is "what have I barely started", so
        // books with no progress row at all are not interesting and sort last.
        Assert.Equal(new[] { "Barely", "Half", "Untouched" }, titles);
    }

    [Fact]
    public void Sort_UnknownKey_FallsBackToTitle()
    {
        _library.AddBook("Bravo");
        _library.AddBook("Alpha");

        var titles = Query(new BookQueryParams { Sort = "nonsense" }).Items.Select(b => b.Title);

        Assert.Equal(new[] { "Alpha", "Bravo" }, titles);
    }

    [Fact]
    public void Sort_KeyIsCaseInsensitive()
    {
        _library.AddBook("Old", dateAdded: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _library.AddBook("New", dateAdded: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var titles = Query(new BookQueryParams { Sort = "DATEADDED", SortOrder = "DESC" })
            .Items.Select(b => b.Title);

        Assert.Equal(new[] { "New", "Old" }, titles);
    }

    //  Pagination

    [Fact]
    public void Paging_AppliesOffsetAndLimit()
    {
        foreach (var name in new[] { "A", "B", "C", "D", "E" })
            _library.AddBook(name);

        var result = Query(new BookQueryParams { Offset = 1, Limit = 2 });

        Assert.Equal(new[] { "B", "C" }, result.Items.Select(b => b.Title));
        Assert.Equal(1, result.Offset);
        Assert.Equal(2, result.Limit);
    }

    [Fact]
    public void Paging_TotalCountReflectsMatchesNotPageSize()
    {
        foreach (var name in new[] { "A", "B", "C", "D", "E" })
            _library.AddBook(name);

        var result = Query(new BookQueryParams { Limit = 2 });

        Assert.Equal(5, result.TotalCount);
        Assert.Equal(2, result.Items.Count);
    }

    [Fact]
    public void Paging_UsesDefaultPageSize_WhenLimitOmitted()
    {
        _library.AddBook("Only");

        Assert.Equal(DefaultPageSize, Query(Params()).Limit);
    }

    [Fact]
    public void Paging_ClampsLimitToMaxPageSize()
    {
        _library.AddBook("Only");

        // A client asking for 10 000 items must not be able to force the server
        // to materialise and serialise the entire library.
        Assert.Equal(MaxPageSize, Query(new BookQueryParams { Limit = 10_000 }).Limit);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Paging_ClampsNonPositiveLimitToOne(int limit)
    {
        _library.AddBook("A");
        _library.AddBook("B");

        var result = Query(new BookQueryParams { Limit = limit });

        Assert.Equal(1, result.Limit);
        Assert.Single(result.Items);
    }

    [Fact]
    public void Paging_ClampsNegativeOffsetToZero()
    {
        _library.AddBook("A");
        _library.AddBook("B");

        var result = Query(new BookQueryParams { Offset = -10 });

        Assert.Equal(0, result.Offset);
        Assert.Equal(2, result.Items.Count);
    }

    [Fact]
    public void Paging_OffsetPastEnd_ReturnsEmptyPageWithRealTotal()
    {
        _library.AddBook("A");
        _library.AddBook("B");

        var result = Query(new BookQueryParams { Offset = 99 });

        Assert.Empty(result.Items);
        Assert.Equal(2, result.TotalCount);
    }

    //  Scoping

    [Fact]
    public void QueryBooks_ExcludesBooksTheUserCannotSee()
    {
        _library.AddBook("Visible");
        _library.AddBook("Hidden", visible: false);

        var result = Query(Params());

        Assert.Equal("Visible", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void QueryBooks_ReturnsNothing_ForUnknownUser()
    {
        _library.AddBook("Visible");
        _library.UserManager
            .Setup(m => m.GetUserById(It.IsAny<Guid>()))
            .Returns((Jellyfin.Database.Implementations.Entities.User?)null);

        var result = Query(Params());

        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalCount);
    }

    [Fact]
    public void GetAllBooks_IgnoresUnsupportedFileTypes()
    {
        _library.AddBook("Real", extension: ".epub");
        _library.AddBook("Not A Book", extension: ".mp4");

        var books = _service.GetAllBooks(_userId);

        Assert.Equal("Real", Assert.Single(books).Name);
    }

    [Fact]
    public void GetAllBooks_IgnoresItemsWhoseFileIsGone()
    {
        _library.AddBook("Present");
        var missing = _library.AddBook("Missing");
        System.IO.File.Delete(missing.Path);

        var books = _service.GetAllBooks(_userId);

        Assert.Equal("Present", Assert.Single(books).Name);
    }

    //  Item-kind coverage
    //
    // Jellyfin indexes a book file under BaseItemKind.Book or BaseItemKind.Video
    // depending on which library type scanned it — comics and PDFs in a mixed
    // library routinely land under Video. The service queries both, and the union
    // is the part that matters: returning only whichever kind happened to match
    // first makes half a mixed library invisible with no error anywhere.

    [Fact]
    public void GetAllBooks_FindsBooksIndexedAsVideo()
    {
        _library.AddBook("Comic", extension: ".cbz", kind: BaseItemKind.Video);

        var books = _service.GetAllBooks(_userId);

        Assert.Equal("Comic", Assert.Single(books).Name);
    }

    [Fact]
    public void GetAllBooks_UnionsBothItemKinds()
    {
        _library.AddBook("Indexed As Book", extension: ".epub");
        _library.AddBook("Indexed As Video", extension: ".cbz", kind: BaseItemKind.Video);

        var names = _service.GetAllBooks(_userId).Select(b => b.Name).OrderBy(n => n);

        Assert.Equal(new[] { "Indexed As Book", "Indexed As Video" }, names);
    }

    [Fact]
    public void GetAllBooks_DoesNotReturnTheSameItemTwice()
    {
        // The kinds are queried separately, so anything matching both would
        // otherwise be counted twice and inflate every aggregate built on top.
        _library.AddBook("Dune");

        var books = _service.GetAllBooks(_userId);

        Assert.Equal(books.Length, books.Select(b => b.Id).Distinct().Count());
    }

    [Fact]
    public void GetAllBooks_StillExcludesNonBookVideos()
    {
        // The Video fallback is only safe because of the format filter; without it
        // the endpoint would start listing the user's films.
        _library.AddBook("A Film", extension: ".mkv", kind: BaseItemKind.Video);

        Assert.Empty(_service.GetAllBooks(_userId));
    }

    [Fact]
    public void QueryBooks_IncludesBooksIndexedAsVideo()
    {
        // Proves the union reaches the paged endpoint, not just GetAllBooks.
        _library.AddBook("Indexed As Book");
        _library.AddBook("Indexed As Video", extension: ".cbr", kind: BaseItemKind.Video);

        var result = Query(Params());

        Assert.Equal(2, result.TotalCount);
    }

    //  Authors

    [Fact]
    public void GetAllAuthors_GroupsAndCountsBooks()
    {
        var root = _library.AddLibraryRoot("Books");
        var herbert = _library.AddFolder("Frank Herbert", root);
        _library.AddBook("Dune", herbert);
        _library.AddBook("Dune Messiah", herbert);
        _library.AddBook("Hogfather", _library.AddFolder("Terry Pratchett", root));

        var authors = _service.GetAllAuthors(_userId);

        Assert.Collection(
            authors,
            a => { Assert.Equal("Frank Herbert", a.Name); Assert.Equal(2, a.BookCount); },
            a => { Assert.Equal("Terry Pratchett", a.Name); Assert.Equal(1, a.BookCount); });
    }

    [Fact]
    public void GetAllAuthors_IsOrderedByName()
    {
        var root = _library.AddLibraryRoot("Books");
        _library.AddBook("Z", _library.AddFolder("Zelazny", root));
        _library.AddBook("A", _library.AddFolder("Adams", root));
        _library.AddBook("M", _library.AddFolder("Mieville", root));

        var names = _service.GetAllAuthors(_userId).Select(a => a.Name);

        Assert.Equal(new[] { "Adams", "Mieville", "Zelazny" }, names);
    }

    [Fact]
    public void GetAllAuthors_TreatsDifferentCasingAsOneAuthor()
    {
        var root = _library.AddLibraryRoot("Books");
        _library.AddBook("One", _library.AddFolder("Frank Herbert", root));
        _library.AddBook("Two", _library.AddFolder("FRANK HERBERT", root));

        var author = Assert.Single(_service.GetAllAuthors(_userId));

        Assert.Equal(2, author.BookCount);
    }

    [Fact]
    public void GetAllAuthors_SkipsBooksWithNoResolvableAuthor()
    {
        _library.AddBook("Anonymous");

        Assert.Empty(_service.GetAllAuthors(_userId));
    }

    [Fact]
    public void GetAllAuthors_ExcludesBooksTheUserCannotSee()
    {
        var root = _library.AddLibraryRoot("Books");
        _library.AddBook("Hidden", _library.AddFolder("Secret Author", root), visible: false);
        _library.AddBook("Shown", _library.AddFolder("Public Author", root));

        var author = Assert.Single(_service.GetAllAuthors(_userId));

        Assert.Equal("Public Author", author.Name);
    }

    //  Stats

    [Fact]
    public void GetCollectionStats_CountsBooksAndAuthors()
    {
        var root = _library.AddLibraryRoot("Books");
        var herbert = _library.AddFolder("Frank Herbert", root);
        _library.AddBook("Dune", herbert);
        _library.AddBook("Dune Messiah", herbert);
        _library.AddBook("Hogfather", _library.AddFolder("Terry Pratchett", root));

        var stats = _service.GetCollectionStats(_userId, Lookup);

        Assert.Equal(3, stats.TotalBooks);
        Assert.Equal(2, stats.TotalAuthors);
    }

    [Fact]
    public void GetCollectionStats_BreaksDownByFormat()
    {
        _library.AddBook("A", extension: ".epub");
        _library.AddBook("B", extension: ".epub");
        _library.AddBook("C", extension: ".cbz");

        var stats = _service.GetCollectionStats(_userId, Lookup);

        Assert.Equal(2, stats.FormatBreakdown["epub"]);
        Assert.Equal(1, stats.FormatBreakdown["cbz"]);
    }

    [Fact]
    public void GetCollectionStats_SumsFileSizes()
    {
        _library.AddBook("A", sizeBytes: 100);
        _library.AddBook("B", sizeBytes: 250);

        Assert.Equal(350, _service.GetCollectionStats(_userId, Lookup).TotalFileSize);
    }

    [Fact]
    public void GetCollectionStats_RecentlyAddedIsNewestFirstAndCappedAtFive()
    {
        for (var i = 1; i <= 7; i++)
            _library.AddBook($"Book {i}", dateAdded: new DateTime(2026, 1, i, 0, 0, 0, DateTimeKind.Utc));

        var recent = _service.GetCollectionStats(_userId, Lookup).RecentlyAdded;

        Assert.Equal(5, recent.Count);
        Assert.Equal(
            new[] { "Book 7", "Book 6", "Book 5", "Book 4", "Book 3" },
            recent.Select(b => b.Title));
    }

    [Fact]
    public void GetCollectionStats_AttachesProgressToRecentlyAdded()
    {
        var book = _library.AddBook("Tracked");
        _progress[book.Id] = new ProgressDto { Percentage = 42 };

        var recent = Assert.Single(_service.GetCollectionStats(_userId, Lookup).RecentlyAdded);

        Assert.Equal(42, recent.Progress!.Percentage);
    }

    [Fact]
    public void GetCollectionStats_IsEmpty_ForAnEmptyLibrary()
    {
        var stats = _service.GetCollectionStats(_userId, Lookup);

        Assert.Equal(0, stats.TotalBooks);
        Assert.Equal(0, stats.TotalAuthors);
        Assert.Equal(0, stats.TotalFileSize);
        Assert.Empty(stats.RecentlyAdded);
        Assert.Empty(stats.FormatBreakdown);
    }

    [Fact]
    public void GetCollectionStats_ExcludesBooksTheUserCannotSee()
    {
        _library.AddBook("Visible", sizeBytes: 10);
        _library.AddBook("Hidden", visible: false, sizeBytes: 999);

        var stats = _service.GetCollectionStats(_userId, Lookup);

        Assert.Equal(1, stats.TotalBooks);
        Assert.Equal(10, stats.TotalFileSize);
    }
}
