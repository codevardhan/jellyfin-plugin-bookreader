using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JellyfinBookReader.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace JellyfinBookReader.Tests.Api;

/// <summary>
/// Endpoint-level behaviour of <c>BookReaderController</c>: status-code mapping and
/// the side effects it owns (page-cache eviction, warm-up publishing).
///
/// Validation attributes on the request DTOs are covered separately — <c>[ApiController]</c>
/// short-circuits those before the action body runs, so they are not reachable from here.
/// </summary>
public class BookReaderControllerEndpointTests : IDisposable
{
    private readonly ControllerHarness _harness = new();
    private readonly Guid _caller = Guid.NewGuid();

    public void Dispose()
    {
        _harness.Dispose();
        GC.SuppressFinalize(this);
    }

    private static T Body<T>(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        return Assert.IsType<T>(ok.Value);
    }

    private static string StatusOf(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var property = ok.Value!.GetType().GetProperty("status");
        Assert.NotNull(property);
        return (string)property!.GetValue(ok.Value)!;
    }

    //  File serving

    [Fact]
    public void GetBookFile_ReturnsTheFileWithItsMimeTypeAndRangeSupport()
    {
        var bookId = _harness.AddBook(".epub");

        var result = _harness.BuildController(_caller).GetBookFile(bookId);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("application/epub+zip", file.ContentType);
        // Readers seek; without range processing every page jump refetches the book.
        Assert.True(file.EnableRangeProcessing);
    }

    [Fact]
    public void GetBookFile_UnknownId_Returns404()
    {
        var result = _harness.BuildController(_caller).GetBookFile(Guid.NewGuid());

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetBookCover_WithNoEmbeddedCover_Returns404()
    {
        // The stub file is not a real archive, so no cover can be extracted.
        var bookId = _harness.AddBook(".epub");

        var result = await _harness.BuildController(_caller).GetBookCover(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetBookCover_UnknownId_Returns404()
    {
        var result = await _harness.BuildController(_caller).GetBookCover(Guid.NewGuid());

        Assert.IsType<NotFoundObjectResult>(result);
    }

    //  Browsing

    [Fact]
    public void GetBook_ReturnsTheMappedBook()
    {
        var bookId = _harness.AddBook(".epub");

        var dto = Body<BookDto>(_harness.BuildController(_caller).GetBook(bookId));

        Assert.Equal(bookId, dto.Id);
        Assert.Equal("epub", dto.Format);
    }

    [Fact]
    public void GetBook_IncludesTheCallersProgress()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        controller.UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 40 });

        var dto = Body<BookDto>(controller.GetBook(bookId));

        Assert.Equal(40, dto.Progress!.Percentage);
    }

    [Fact]
    public void GetBook_DoesNotLeakAnotherUsersProgress()
    {
        var bookId = _harness.AddBook();
        _harness.BuildController(_caller).UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 40 });

        var dto = Body<BookDto>(_harness.BuildController(Guid.NewGuid()).GetBook(bookId));

        Assert.Null(dto.Progress);
    }

    [Fact]
    public void GetBooks_ReturnsAPagedEnvelope()
    {
        var result = _harness.BuildController(_caller).GetBooks(new BookQueryParams());

        var paged = Body<PagedResult<BookDto>>(result);
        Assert.Equal(0, paged.TotalCount);
        // Plugin.Instance is null under test, so the controller's own fallbacks apply.
        Assert.Equal(20, paged.Limit);
    }

    [Fact]
    public void GetAuthors_ReturnsASelfDescribingEnvelope()
    {
        var paged = Body<PagedResult<AuthorDto>>(_harness.BuildController(_caller).GetAuthors());

        // The endpoint is unpaged, so limit must report the full size rather than 0,
        // otherwise clients paginate against a page size of nothing.
        Assert.Equal(paged.TotalCount, paged.Limit);
        Assert.Equal(0, paged.Offset);
    }

    [Fact]
    public void GetStats_ReturnsCollectionStats()
    {
        var stats = Body<CollectionStatsDto>(_harness.BuildController(_caller).GetStats());

        Assert.Equal(0, stats.TotalBooks);
    }

    //  Progress

    [Fact]
    public void GetProgress_BeforeAnyUpdate_Returns404()
    {
        var bookId = _harness.AddBook();

        var result = _harness.BuildController(_caller).GetProgress(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void UpdateProgress_ThenGetProgress_RoundTrips()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);

        controller.UpdateProgress(bookId, new ProgressUpdateDto
        {
            Percentage = 42.5,
            CurrentPage = 17,
            Position = "epubcfi(/6/4!/4/2)",
        });

        var progress = Body<ProgressDto>(controller.GetProgress(bookId));
        Assert.Equal(42.5, progress.Percentage);
        Assert.Equal(17, progress.CurrentPage);
        Assert.Equal("epubcfi(/6/4!/4/2)", progress.Position);
    }

    [Fact]
    public void UpdateProgress_ForAnUnknownBook_Returns404()
    {
        var result = _harness.BuildController(_caller)
            .UpdateProgress(Guid.NewGuid(), new ProgressUpdateDto { Percentage = 10 });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void UpdateProgress_ReportsUpdated()
    {
        var bookId = _harness.AddBook();

        var result = _harness.BuildController(_caller)
            .UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 10 });

        Assert.Equal("updated", StatusOf(result));
    }

    [Fact]
    public void UpdateProgress_WithAStaleTimestamp_Returns409()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        controller.UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 80 });

        // An offline client replaying an old write must not clobber newer progress.
        var result = controller.UpdateProgress(bookId, new ProgressUpdateDto
        {
            Percentage = 5,
            LastReadAt = DateTime.UtcNow.AddDays(-1),
        });

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public void UpdateProgress_ConflictLeavesServerProgressIntact()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        controller.UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 80 });

        controller.UpdateProgress(bookId, new ProgressUpdateDto
        {
            Percentage = 5,
            LastReadAt = DateTime.UtcNow.AddDays(-1),
        });

        Assert.Equal(80, Body<ProgressDto>(controller.GetProgress(bookId)).Percentage);
    }

    [Fact]
    public void UpdateProgress_AtOneHundredPercent_MarksTheBookFinished()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);

        controller.UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 100, IsFinished = false });

        Assert.True(Body<ProgressDto>(controller.GetProgress(bookId)).IsFinished);
    }

    [Fact]
    public void DeleteProgress_RemovesIt()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        controller.UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 50 });

        Assert.Equal("deleted", StatusOf(controller.DeleteProgress(bookId)));
        Assert.IsType<NotFoundObjectResult>(controller.GetProgress(bookId));
    }

    [Fact]
    public void DeleteProgress_WhenThereIsNone_Returns404()
    {
        var bookId = _harness.AddBook();

        var result = _harness.BuildController(_caller).DeleteProgress(bookId);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void BatchUpdateProgress_AppliesEveryItem()
    {
        var first = _harness.AddBook();
        var second = _harness.AddBook();
        var controller = _harness.BuildController(_caller);

        var response = Body<BatchProgressResponse>(controller.BatchUpdateProgress(new BatchProgressRequest
        {
            Updates = new List<BatchProgressItem>
            {
                new() { BookId = first, Percentage = 10 },
                new() { BookId = second, Percentage = 20 },
            },
        }));

        Assert.Equal(2, response.Results.Count);
        Assert.All(response.Results, r => Assert.Equal("updated", r.Status));
        Assert.Equal(10, Body<ProgressDto>(controller.GetProgress(first)).Percentage);
        Assert.Equal(20, Body<ProgressDto>(controller.GetProgress(second)).Percentage);
    }

    [Fact]
    public void BatchUpdateProgress_WithNoItems_Returns400()
    {
        var result = _harness.BuildController(_caller)
            .BatchUpdateProgress(new BatchProgressRequest { Updates = new List<BatchProgressItem>() });

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void BatchUpdateProgress_OverTheItemLimit_Returns400()
    {
        var request = new BatchProgressRequest
        {
            Updates = Enumerable.Range(0, PayloadLimits.BatchMaxItems + 1)
                .Select(_ => new BatchProgressItem { BookId = Guid.NewGuid() })
                .ToList(),
        };

        // Belt and braces: the DTO attribute normally rejects this first, but the
        // in-body guard has to hold on its own if that attribute is ever dropped.
        var result = _harness.BuildController(_caller).BatchUpdateProgress(request);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void BatchUpdateProgress_ReportsPerItemConflicts()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        controller.UpdateProgress(bookId, new ProgressUpdateDto { Percentage = 90 });

        var response = Body<BatchProgressResponse>(controller.BatchUpdateProgress(new BatchProgressRequest
        {
            Updates = new List<BatchProgressItem>
            {
                new() { BookId = bookId, Percentage = 1, LastReadAt = DateTime.UtcNow.AddDays(-1) },
            },
        }));

        // The batch as a whole still succeeds; the conflict is reported per item so a
        // client can merge just the ones that diverged.
        var single = Assert.Single(response.Results);
        Assert.Equal("conflict", single.Status);
        Assert.NotNull(single.ServerProgress);
    }

    //  Sessions

    [Fact]
    public void StartSession_Returns201WithASessionId()
    {
        var bookId = _harness.AddBook();

        var result = _harness.BuildController(_caller)
            .StartSession(new StartSessionRequest { BookId = bookId });

        var created = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status201Created, created.StatusCode);
        var body = Assert.IsType<StartSessionResponse>(created.Value);
        Assert.False(string.IsNullOrWhiteSpace(body.SessionId));
    }

    [Fact]
    public void StartSession_ForAnUnknownBook_Returns404()
    {
        var result = _harness.BuildController(_caller)
            .StartSession(new StartSessionRequest { BookId = Guid.NewGuid() });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void StartSession_QueuesWarmUpForAStreamableBook()
    {
        _harness.AddStreamingService(new FakeStreamingService(".cbz"));
        var bookId = _harness.AddBook(".cbz");

        _harness.BuildController(_caller).StartSession(new StartSessionRequest { BookId = bookId });

        var request = Assert.Single(_harness.DrainWarmUpRequests());
        Assert.Equal(bookId, request.BookId);
        Assert.Equal(0, request.StartPage);
        Assert.Equal(10, request.PageCount);
    }

    [Fact]
    public void StartSession_DoesNotQueueWarmUpForANonStreamableBook()
    {
        // No streaming service registered, so nothing can be pre-extracted.
        var bookId = _harness.AddBook(".pdf");

        _harness.BuildController(_caller).StartSession(new StartSessionRequest { BookId = bookId });

        Assert.Empty(_harness.DrainWarmUpRequests());
    }

    [Fact]
    public void Heartbeat_KeepsAnOpenSessionAlive()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        var sessionId = StartSessionId(controller, bookId);

        Assert.Equal("ok", StatusOf(controller.Heartbeat(new HeartbeatRequest { SessionId = sessionId })));
    }

    [Fact]
    public void Heartbeat_WithAnEmptySessionId_Returns400()
    {
        var result = _harness.BuildController(_caller)
            .Heartbeat(new HeartbeatRequest { SessionId = string.Empty });

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void Heartbeat_ForAnUnknownSession_Returns404()
    {
        var result = _harness.BuildController(_caller)
            .Heartbeat(new HeartbeatRequest { SessionId = "no-such-session" });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void Heartbeat_AfterTheSessionEnded_Returns404()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        var sessionId = StartSessionId(controller, bookId);
        controller.EndSession(new EndSessionRequest { SessionId = sessionId });

        var result = controller.Heartbeat(new HeartbeatRequest { SessionId = sessionId });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void EndSession_ClosesTheSession()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        var sessionId = StartSessionId(controller, bookId);

        var result = controller.EndSession(new EndSessionRequest
        {
            SessionId = sessionId,
            PagesRead = 12,
            PercentageAdvanced = 15.5,
        });

        Assert.Equal("ended", StatusOf(result));
    }

    [Fact]
    public void EndSession_WithAnEmptySessionId_Returns400()
    {
        var result = _harness.BuildController(_caller)
            .EndSession(new EndSessionRequest { SessionId = string.Empty });

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void EndSession_ForAnUnknownSession_Returns404()
    {
        var result = _harness.BuildController(_caller)
            .EndSession(new EndSessionRequest { SessionId = "no-such-session" });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void EndSession_Twice_Returns404TheSecondTime()
    {
        var bookId = _harness.AddBook();
        var controller = _harness.BuildController(_caller);
        var sessionId = StartSessionId(controller, bookId);
        controller.EndSession(new EndSessionRequest { SessionId = sessionId });

        var result = controller.EndSession(new EndSessionRequest { SessionId = sessionId });

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task EndSession_EvictsTheBooksPageCache()
    {
        _harness.AddStreamingService(new FakeStreamingService(".cbz"));
        var bookId = _harness.AddBook(".cbz");
        var controller = _harness.BuildController(_caller);
        var sessionId = StartSessionId(controller, bookId);
        await controller.GetPage(bookId, 0);
        Assert.True(_harness.PageCache.HasPage(bookId, 0));

        controller.EndSession(new EndSessionRequest { SessionId = sessionId });

        // Pages are only useful while someone is reading; holding them after the
        // session ends is what made the cache grow without bound.
        Assert.False(_harness.PageCache.HasPage(bookId, 0));
    }

    [Fact]
    public void GetSessionStats_WithoutAUserId_ReturnsTheCallersOwnStats()
    {
        var stats = Body<ReadingStatsDto>(_harness.BuildController(_caller).GetSessionStats(null));

        Assert.Equal(_caller.ToString(), stats.UserId);
    }

    //  Streaming

    [Fact]
    public async Task GetManifest_ForAStreamableBook_ReportsThePageCount()
    {
        _harness.AddStreamingService(new FakeStreamingService(".cbz", pageCount: 42));
        var bookId = _harness.AddBook(".cbz");

        var manifest = Body<BookManifestDto>(await _harness.BuildController(_caller).GetManifest(bookId));

        Assert.True(manifest.IsStreamable);
        Assert.Equal(42, manifest.TotalPages);
        Assert.Equal("cbz", manifest.Format);
        Assert.Equal(bookId, manifest.BookId);
    }

    [Fact]
    public async Task GetManifest_ForANonStreamableBook_Returns200NotAnError()
    {
        var bookId = _harness.AddBook(".pdf");

        var manifest = Body<BookManifestDto>(await _harness.BuildController(_caller).GetManifest(bookId));

        // Clients branch on isStreamable; an error status here would force them to
        // treat "this format has no pages" as a failure.
        Assert.False(manifest.IsStreamable);
        Assert.Equal(0, manifest.TotalPages);
        Assert.Equal("pdf", manifest.Format);
    }

    [Fact]
    public async Task GetManifest_UnknownId_Returns404()
    {
        var result = await _harness.BuildController(_caller).GetManifest(Guid.NewGuid());

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetPage_OnACacheMiss_ExtractsAndMarksTheResponseMiss()
    {
        _harness.AddStreamingService(new FakeStreamingService(".cbz"));
        var bookId = _harness.AddBook(".cbz");
        var controller = _harness.BuildController(_caller);

        var result = await controller.GetPage(bookId, 0);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/jpeg", file.ContentType);
        Assert.Equal("MISS", controller.Response.Headers["X-Cache"]);
    }

    [Fact]
    public async Task GetPage_OnASecondRequest_IsServedFromCache()
    {
        var streaming = new FakeStreamingService(".cbz");
        _harness.AddStreamingService(streaming);
        var bookId = _harness.AddBook(".cbz");

        await _harness.BuildController(_caller).GetPage(bookId, 0);
        var second = _harness.BuildController(_caller);
        var result = await second.GetPage(bookId, 0);

        Assert.IsType<FileContentResult>(result);
        Assert.Equal("HIT", second.Response.Headers["X-Cache"]);
        // One extraction total: the second request must not re-open the archive.
        Assert.Equal(1, streaming.GetPageCalls);
    }

    [Fact]
    public async Task GetPage_QueuesAPrefetchWindowAfterAMiss()
    {
        _harness.AddStreamingService(new FakeStreamingService(".cbz"));
        var bookId = _harness.AddBook(".cbz");

        await _harness.BuildController(_caller).GetPage(bookId, 3);

        var request = Assert.Single(_harness.DrainWarmUpRequests());
        Assert.Equal(4, request.StartPage);
        Assert.Equal(5, request.PageCount);
    }

    [Fact]
    public async Task GetPage_ForANonStreamableFormat_Returns422()
    {
        var bookId = _harness.AddBook(".pdf");

        var result = await _harness.BuildController(_caller).GetPage(bookId, 0);

        Assert.IsType<UnprocessableEntityObjectResult>(result);
    }

    [Fact]
    public async Task GetPage_PastTheEndOfTheBook_Returns404()
    {
        _harness.AddStreamingService(new FakeStreamingService(".cbz", pageCount: 3));
        var bookId = _harness.AddBook(".cbz");

        var result = await _harness.BuildController(_caller).GetPage(bookId, 99);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetPage_UnknownId_Returns404()
    {
        var result = await _harness.BuildController(_caller).GetPage(Guid.NewGuid(), 0);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    //  Client data

    [Fact]
    public void GetClientData_BeforeAnyPush_Returns404()
    {
        var result = _harness.BuildController(_caller).GetClientData(Guid.NewGuid());

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void UpdateClientData_ThenGet_ReturnsTheBlobVerbatim()
    {
        var bookId = Guid.NewGuid();
        var controller = _harness.BuildController(_caller);
        const string Blob = "{\"bookmarks\":[{\"cfi\":\"/6/4\",\"note\":\"hi\"}]}";

        controller.UpdateClientData(bookId, new ClientDataUpdateDto { Data = Blob });

        Assert.Equal(Blob, Body<ClientDataDto>(controller.GetClientData(bookId)).Data);
    }

    [Fact]
    public void UpdateClientData_DoesNotRequireTheBookToExist()
    {
        // Client data is keyed by book ID but never validated against the library, so
        // a client can sync notes for a book that has since been removed.
        var result = _harness.BuildController(_caller)
            .UpdateClientData(Guid.NewGuid(), new ClientDataUpdateDto { Data = "{}" });

        Assert.IsType<OkObjectResult>(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void UpdateClientData_NormalisesABlankBlobToEmptyJson(string blob)
    {
        var bookId = Guid.NewGuid();
        var controller = _harness.BuildController(_caller);

        controller.UpdateClientData(bookId, new ClientDataUpdateDto { Data = blob });

        // Clients parse this with JSON.parse; an empty string would throw on read.
        Assert.Equal("{}", Body<ClientDataDto>(controller.GetClientData(bookId)).Data);
    }

    [Fact]
    public void UpdateClientData_WithAStaleTimestamp_Returns409()
    {
        var bookId = Guid.NewGuid();
        var controller = _harness.BuildController(_caller);
        controller.UpdateClientData(bookId, new ClientDataUpdateDto { Data = "{\"v\":2}" });

        var result = controller.UpdateClientData(bookId, new ClientDataUpdateDto
        {
            Data = "{\"v\":1}",
            UpdatedAt = DateTime.UtcNow.AddDays(-1),
        });

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public void UpdateClientData_ConflictLeavesServerDataIntact()
    {
        var bookId = Guid.NewGuid();
        var controller = _harness.BuildController(_caller);
        controller.UpdateClientData(bookId, new ClientDataUpdateDto { Data = "{\"v\":2}" });

        controller.UpdateClientData(bookId, new ClientDataUpdateDto
        {
            Data = "{\"v\":1}",
            UpdatedAt = DateTime.UtcNow.AddDays(-1),
        });

        Assert.Equal("{\"v\":2}", Body<ClientDataDto>(controller.GetClientData(bookId)).Data);
    }

    [Fact]
    public void ClientData_IsScopedPerUser()
    {
        var bookId = Guid.NewGuid();
        _harness.BuildController(_caller)
            .UpdateClientData(bookId, new ClientDataUpdateDto { Data = "{\"mine\":true}" });

        var other = _harness.BuildController(Guid.NewGuid());

        Assert.IsType<NotFoundObjectResult>(other.GetClientData(bookId));
    }

    [Fact]
    public void DeleteClientData_RemovesIt()
    {
        var bookId = Guid.NewGuid();
        var controller = _harness.BuildController(_caller);
        controller.UpdateClientData(bookId, new ClientDataUpdateDto { Data = "{}" });

        Assert.Equal("deleted", StatusOf(controller.DeleteClientData(bookId)));
        Assert.IsType<NotFoundObjectResult>(controller.GetClientData(bookId));
    }

    [Fact]
    public void DeleteClientData_WhenThereIsNone_Returns404()
    {
        var result = _harness.BuildController(_caller).DeleteClientData(Guid.NewGuid());

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public void BatchUpdateClientData_AppliesEveryItem()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var controller = _harness.BuildController(_caller);

        var response = Body<BatchClientDataResponse>(controller.BatchUpdateClientData(
            new BatchClientDataRequest
            {
                Updates = new List<BatchClientDataItem>
                {
                    new() { BookId = first, Data = "{\"a\":1}" },
                    new() { BookId = second, Data = "{\"b\":2}" },
                },
            }));

        Assert.Equal(2, response.Results.Count);
        Assert.All(response.Results, r => Assert.Equal("updated", r.Status));
        Assert.Equal("{\"a\":1}", Body<ClientDataDto>(controller.GetClientData(first)).Data);
    }

    [Fact]
    public void BatchUpdateClientData_OverTheItemLimit_Returns400()
    {
        var request = new BatchClientDataRequest
        {
            Updates = Enumerable.Range(0, PayloadLimits.BatchMaxItems + 1)
                .Select(_ => new BatchClientDataItem { BookId = Guid.NewGuid() })
                .ToList(),
        };

        var result = _harness.BuildController(_caller).BatchUpdateClientData(request);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void BatchUpdateClientData_WithNoItems_Succeeds()
    {
        // Unlike the progress batch this is not rejected: an empty sync is a no-op,
        // which is the natural result for a client with nothing pending.
        var result = _harness.BuildController(_caller)
            .BatchUpdateClientData(new BatchClientDataRequest());

        Assert.Empty(Body<BatchClientDataResponse>(result).Results);
    }

    [Fact]
    public void BatchUpdateClientData_ReportsPerItemConflicts()
    {
        var bookId = Guid.NewGuid();
        var controller = _harness.BuildController(_caller);
        controller.UpdateClientData(bookId, new ClientDataUpdateDto { Data = "{\"v\":2}" });

        var response = Body<BatchClientDataResponse>(controller.BatchUpdateClientData(
            new BatchClientDataRequest
            {
                Updates = new List<BatchClientDataItem>
                {
                    new()
                    {
                        BookId = bookId,
                        Data = "{\"v\":1}",
                        UpdatedAt = DateTime.UtcNow.AddDays(-1),
                    },
                },
            }));

        var single = Assert.Single(response.Results);
        Assert.Equal("conflict", single.Status);
        Assert.NotNull(single.ServerData);
    }

    private static string StartSessionId(
        JellyfinBookReader.Api.BookReaderController controller, Guid bookId)
    {
        var result = controller.StartSession(new StartSessionRequest { BookId = bookId });
        var created = Assert.IsType<ObjectResult>(result);
        return Assert.IsType<StartSessionResponse>(created.Value).SessionId;
    }
}
