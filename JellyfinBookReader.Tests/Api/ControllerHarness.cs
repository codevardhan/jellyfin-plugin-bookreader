using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using JellyfinBookReader.Api;
using JellyfinBookReader.Data;
using JellyfinBookReader.Dto;
using JellyfinBookReader.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace JellyfinBookReader.Tests.Api;

/// <summary>
/// Builds a <see cref="BookReaderController"/> over a real service graph — real
/// repositories against a temp SQLite file, a real page cache and a real warm-up
/// channel — with only the two Jellyfin server dependencies mocked.
///
/// Going through the real services is deliberate: most of the controller's behaviour
/// is the handoff between them (status-code mapping, cache eviction, warm-up
/// publishing), and that is exactly what a mock of each service would hide.
/// </summary>
public sealed class ControllerHarness : IDisposable
{
    private const string UserIdClaim = "Jellyfin-UserId";
    private const string IsApiKeyClaim = "Jellyfin-IsApiKey";

    private readonly TestDbFixture _fixture = new();
    private readonly string _tempDir;
    private readonly List<IBookStreamingService> _streamingServices = new();

    public ControllerHarness()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_ctrl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        PageCache = new BookPageCache(NullLogger<BookPageCache>.Instance);

        // Unbounded so that assertions about what was published never race with a
        // full-channel drop, which is a real behaviour but not what is under test.
        WarmUpChannel = Channel.CreateUnbounded<WarmUpRequest>();

        // GetBookItem falls back to a query when GetItemById misses, so an unstubbed
        // GetItemsResult would surface as a NullReferenceException instead of a 404.
        LibraryManager
            .Setup(m => m.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns(new QueryResult<BaseItem>(new List<BaseItem>()));
    }

    public Mock<ILibraryManager> LibraryManager { get; } = new();

    public Mock<IUserManager> UserManager { get; } = new();

    public BookPageCache PageCache { get; }

    public Channel<WarmUpRequest> WarmUpChannel { get; }

    public BookReaderDbContext Db => _fixture.DbContext;

    /// <summary>Registers a streaming service; must be called before BuildController.</summary>
    public void AddStreamingService(IBookStreamingService service) => _streamingServices.Add(service);

    /// <summary>
    /// Registers a readable book and wires the library + user mocks so that
    /// <c>GetBookItem</c> resolves it for any caller.
    /// </summary>
    public Guid AddBook(string extension = ".epub", bool visible = true, byte[]? content = null)
    {
        var itemId = Guid.NewGuid();
        var path = Path.Combine(_tempDir, $"{itemId:N}{extension}");
        File.WriteAllBytes(path, content ?? new byte[] { 0x50, 0x4B, 0x03, 0x04 });

        var book = new Mock<Book> { CallBase = true };
        book.Object.Id = itemId;
        book.Object.Path = path;
        book.Object.Name = $"Book {itemId:N}";

        // Assigned explicitly: reading SortName without one makes BaseItem derive it
        // via the static ConfigurationManager, which no server has populated here.
        book.Object.SortName = book.Object.Name;

        book.Setup(b => b.IsVisibleStandalone(It.IsAny<User>())).Returns(visible);

        LibraryManager.Setup(m => m.GetItemById(itemId)).Returns(book.Object);
        UserManager.Setup(m => m.GetUserById(It.IsAny<Guid>()))
            .Returns(new User("reader", "Default", "Default"));

        return itemId;
    }

    /// <summary>The on-disk path of a book previously added via <see cref="AddBook"/>.</summary>
    public string PathOf(Guid itemId) =>
        LibraryManager.Object.GetItemById(itemId)!.Path!;

    /// <summary>
    /// Builds a controller carrying the claims Jellyfin's authentication handler
    /// would actually emit for this kind of caller.
    /// </summary>
    public BookReaderController BuildController(Guid callerId, bool isAdmin = false, bool isApiKey = false)
    {
        var progressRepo = new ProgressRepository(Db, NullLogger<ProgressRepository>.Instance);
        var sessionRepo = new SessionRepository(Db, NullLogger<SessionRepository>.Instance);
        var clientDataRepo = new ClientDataRepository(Db, NullLogger<ClientDataRepository>.Instance);

        var streamingFactory = new StreamingServiceFactory(_streamingServices);

        var controller = new BookReaderController(
            new BookService(LibraryManager.Object, UserManager.Object, NullLogger<BookService>.Instance),
            // The real extractor chain, in registration order, so the endpoint tests
            // exercise the same fallback behaviour the server wires up.
            new CoverService(
                new ICoverExtractor[]
                {
                    new EpubCoverExtractor(NullLogger<EpubCoverExtractor>.Instance),
                    new FirstPageCoverExtractor(
                        streamingFactory, NullLogger<FirstPageCoverExtractor>.Instance),
                },
                NullLogger<CoverService>.Instance),
            new ProgressService(progressRepo, NullLogger<ProgressService>.Instance),
            new SessionService(
                sessionRepo, progressRepo, LibraryManager.Object, NullLogger<SessionService>.Instance),
            new ClientDataService(clientDataRepo, NullLogger<ClientDataService>.Instance),
            streamingFactory,
            PageCache,
            WarmUpChannel,
            NullLogger<BookReaderController>.Instance);

        var claims = new List<Claim>
        {
            new(UserIdClaim, callerId.ToString("N")),

            // Emitted unconditionally by CustomAuthenticationHandler, for every
            // caller — which is exactly why its presence must never imply admin.
            new(IsApiKeyClaim, isApiKey ? "True" : "False"),

            new(ClaimTypes.Role, isAdmin ? "Administrator" : "User"),
        };

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
            },
        };

        return controller;
    }

    /// <summary>Drains everything currently queued for warm-up.</summary>
    public List<WarmUpRequest> DrainWarmUpRequests()
    {
        var requests = new List<WarmUpRequest>();
        while (WarmUpChannel.Reader.TryRead(out var request))
            requests.Add(request);
        return requests;
    }

    public void Dispose()
    {
        _fixture.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
/// A streaming service with a fixed page count, so page/manifest behaviour can be
/// exercised without building real CBZ or EPUB archives.
/// </summary>
public sealed class FakeStreamingService : IBookStreamingService
{
    private readonly string _extension;
    private readonly int _pageCount;

    public FakeStreamingService(string extension = ".epub", int pageCount = 10)
    {
        _extension = extension;
        _pageCount = pageCount;
    }

    public int GetPageCalls { get; private set; }

    public string ContentType { get; set; } = "image/jpeg";

    public bool CanStream(string filePath) =>
        Path.GetExtension(filePath).Equals(_extension, StringComparison.OrdinalIgnoreCase);

    public Task<int> GetPageCountAsync(string filePath, CancellationToken ct = default) =>
        Task.FromResult(_pageCount);

    public Task<(Stream? Stream, string? ContentType)> GetPageAsync(
        string filePath, int pageIndex, CancellationToken ct = default)
    {
        GetPageCalls++;

        if (pageIndex >= _pageCount)
            return Task.FromResult<(Stream?, string?)>((null, null));

        var payload = new MemoryStream(new[] { (byte)pageIndex, (byte)0xFF });
        return Task.FromResult<(Stream?, string?)>((payload, ContentType));
    }
}
