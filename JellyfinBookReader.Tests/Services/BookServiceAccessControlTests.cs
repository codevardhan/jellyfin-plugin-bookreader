using System;
using System.IO;
using Jellyfin.Database.Implementations.Entities;
using JellyfinBookReader.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace JellyfinBookReader.Tests.Services;

/// <summary>
/// Regression tests for the library ACL on by-ID lookups.
///
/// Before this check existed, <see cref="BookService.GetBookItem"/> resolved any item
/// by GUID with no permission check at all, so a user restricted to one library could
/// enumerate IDs and download book files from libraries they had no access to.
/// </summary>
public class BookServiceAccessControlTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _bookPath;
    private readonly Mock<ILibraryManager> _libraryManager = new();
    private readonly Mock<IUserManager> _userManager = new();
    private readonly BookService _service;

    public BookServiceAccessControlTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_acl_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        // GetBookItem requires the file to exist on disk before it reaches the ACL check.
        _bookPath = Path.Combine(_tempDir, "book.epub");
        File.WriteAllBytes(_bookPath, new byte[] { 0x50, 0x4B, 0x03, 0x04 });

        _service = new BookService(
            _libraryManager.Object,
            _userManager.Object,
            NullLogger<BookService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private static User MakeUser() => new("reader", "Default", "Default");

    /// <summary>
    /// Builds a book whose visibility to any user is fixed by <paramref name="visible"/>.
    /// </summary>
    private Mock<Book> MakeBook(bool visible)
    {
        var book = new Mock<Book> { CallBase = true };
        book.Object.Path = _bookPath;
        book.Setup(b => b.IsVisibleStandalone(It.IsAny<User>())).Returns(visible);
        return book;
    }

    [Fact]
    public void GetBookItem_ReturnsItem_WhenUserCanSeeTheLibrary()
    {
        var itemId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        _libraryManager.Setup(m => m.GetItemById(itemId)).Returns(MakeBook(visible: true).Object);
        _userManager.Setup(m => m.GetUserById(userId)).Returns(MakeUser());

        Assert.NotNull(_service.GetBookItem(itemId, userId));
    }

    [Fact]
    public void GetBookItem_ReturnsNull_WhenUserCannotSeeTheLibrary()
    {
        var itemId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        _libraryManager.Setup(m => m.GetItemById(itemId)).Returns(MakeBook(visible: false).Object);
        _userManager.Setup(m => m.GetUserById(userId)).Returns(MakeUser());

        // Null rather than a distinct "forbidden" result: callers turn this into a 404
        // so that IDs in inaccessible libraries are not enumerable.
        Assert.Null(_service.GetBookItem(itemId, userId));
    }

    [Fact]
    public void GetBookItem_ReturnsNull_WhenUserIsUnknown()
    {
        var itemId = Guid.NewGuid();

        _libraryManager.Setup(m => m.GetItemById(itemId)).Returns(MakeBook(visible: true).Object);
        _userManager.Setup(m => m.GetUserById(It.IsAny<Guid>())).Returns((User?)null);

        Assert.Null(_service.GetBookItem(itemId, Guid.NewGuid()));
    }

    [Fact]
    public void GetBookItem_ChecksVisibilityAgainstTheResolvedUser()
    {
        var itemId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var user = MakeUser();
        var book = MakeBook(visible: true);

        _libraryManager.Setup(m => m.GetItemById(itemId)).Returns(book.Object);
        _userManager.Setup(m => m.GetUserById(userId)).Returns(user);

        _service.GetBookItem(itemId, userId);

        book.Verify(b => b.IsVisibleStandalone(user), Times.Once);
    }
}
