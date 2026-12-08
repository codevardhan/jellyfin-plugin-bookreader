using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace JellyfinBookReader.Tests.Api;

/// <summary>
/// Authorization regression tests for <c>BookReaderController</c>.
///
/// Two defects are covered here, both of which this suite would have caught:
///
/// 1. Privilege escalation. The admin check used to test for the mere *presence* of
///    the "Jellyfin-IsApiKey" claim. Jellyfin emits that claim on every authenticated
///    request with a value of "True" or "False", so the check returned true for every
///    logged-in user and anyone could read anyone else's reading statistics.
///
/// 2. Library ACL bypass. By-ID lookups resolved any item with no permission check,
///    so a user could download book files from libraries they had no access to.
/// </summary>
public class BookReaderControllerAuthTests : IDisposable
{
    private readonly ControllerHarness _harness = new();

    public void Dispose()
    {
        _harness.Dispose();
        GC.SuppressFinalize(this);
    }

    //  Privilege escalation

    [Fact]
    public void GetSessionStats_ForAnotherUser_IsForbiddenForNonAdmin()
    {
        var result = _harness.BuildController(Guid.NewGuid(), isAdmin: false)
            .GetSessionStats(Guid.NewGuid());

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
    }

    [Fact]
    public void GetSessionStats_ForAnotherUser_IsAllowedForAdmin()
    {
        var result = _harness.BuildController(Guid.NewGuid(), isAdmin: true)
            .GetSessionStats(Guid.NewGuid());

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public void GetSessionStats_ForSelf_IsAllowedForNonAdmin()
    {
        var caller = Guid.NewGuid();

        var result = _harness.BuildController(caller, isAdmin: false).GetSessionStats(caller);

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public void GetSessionStats_ApiKeyCaller_IsTreatedAsAdmin()
    {
        // API keys carry the Administrator role, so they keep cross-user access.
        var result = _harness.BuildController(Guid.NewGuid(), isAdmin: true, isApiKey: true)
            .GetSessionStats(Guid.NewGuid());

        Assert.IsType<OkObjectResult>(result);
    }

    //  Library ACL

    [Fact]
    public void GetBook_InInaccessibleLibrary_Returns404()
    {
        var bookId = _harness.AddBook(visible: false);

        var result = _harness.BuildController(Guid.NewGuid()).GetBook(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void GetBookFile_InInaccessibleLibrary_Returns404()
    {
        var bookId = _harness.AddBook(visible: false);

        var result = _harness.BuildController(Guid.NewGuid()).GetBookFile(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void GetBook_AdminStillCannotBypassLibraryPermissions()
    {
        // Being an administrator does not widen library visibility; the ACL is
        // evaluated per user, not per role.
        var bookId = _harness.AddBook(visible: false);

        var result = _harness.BuildController(Guid.NewGuid(), isAdmin: true).GetBook(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetManifest_InInaccessibleLibrary_Returns404()
    {
        var bookId = _harness.AddBook(visible: false);

        var result = await _harness.BuildController(Guid.NewGuid()).GetManifest(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetPage_InInaccessibleLibrary_Returns404()
    {
        _harness.AddStreamingService(new FakeStreamingService(".cbz"));
        var bookId = _harness.AddBook(".cbz", visible: false);

        var result = await _harness.BuildController(Guid.NewGuid()).GetPage(bookId, 0);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetBookCover_InInaccessibleLibrary_Returns404()
    {
        var bookId = _harness.AddBook(visible: false);

        var result = await _harness.BuildController(Guid.NewGuid()).GetBookCover(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void StartSession_InInaccessibleLibrary_Returns404()
    {
        var bookId = _harness.AddBook(visible: false);

        var result = _harness.BuildController(Guid.NewGuid())
            .StartSession(new JellyfinBookReader.Dto.StartSessionRequest { BookId = bookId });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void UpdateProgress_InInaccessibleLibrary_Returns404()
    {
        var bookId = _harness.AddBook(visible: false);

        var result = _harness.BuildController(Guid.NewGuid())
            .UpdateProgress(bookId, new JellyfinBookReader.Dto.ProgressUpdateDto { Percentage = 10 });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    //  Page bounds

    [Fact]
    public async Task GetPage_NegativePageNumber_Returns400()
    {
        var result = await _harness.BuildController(Guid.NewGuid()).GetPage(Guid.NewGuid(), -1);

        Assert.IsType<BadRequestObjectResult>(result);
    }
}
