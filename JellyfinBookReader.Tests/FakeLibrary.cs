using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Moq;
using Xunit;

namespace JellyfinBookReader.Tests;

/// <summary>
/// Tests that build a library graph must not run in parallel: <c>BaseItem.GetParent()</c>
/// resolves parents through the static <c>BaseItem.LibraryManager</c>, which
/// <see cref="FakeLibrary"/> has to swap out for the duration of a test.
/// </summary>
[CollectionDefinition(FakeLibrary.CollectionName, DisableParallelization = true)]
public class LibraryGraphCollection
{
}

/// <summary>
/// An in-memory stand-in for a Jellyfin library.
///
/// Books in Jellyfin are a graph, not a flat list — author resolution, library-root
/// detection and the library ACL all walk the parent chain. That chain is traversed
/// via <c>BaseItem.GetParent()</c>, which is non-virtual and reads the static
/// <c>BaseItem.LibraryManager</c>, so building a realistic graph means installing a
/// library manager globally and restoring it afterwards.
/// </summary>
public sealed class FakeLibrary : IDisposable
{
    public const string CollectionName = "LibraryGraph";

    private readonly ILibraryManager? _previousStatic;
    private readonly Dictionary<Guid, BaseItem> _items = new();
    private readonly List<BaseItem> _queryable = new();

    // BaseItem.GetBaseItemKind() is Enum.Parse(GetType().Name), which throws for a
    // Moq proxy ("BookProxy" is not a BaseItemKind). The kind is therefore recorded
    // at registration time and never derived from the runtime type.
    private readonly Dictionary<Guid, BaseItemKind> _kinds = new();
    private readonly string _tempDir;

    public FakeLibrary()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_fakelib_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        LibraryManager = new Mock<ILibraryManager>();
        UserManager = new Mock<IUserManager>();

        LibraryManager
            .Setup(m => m.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => _items.TryGetValue(id, out var item) ? item : null);

        LibraryManager
            .Setup(m => m.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => Query(q));

        // Default: every user exists and can see everything. Individual tests narrow this.
        UserManager
            .Setup(m => m.GetUserById(It.IsAny<Guid>()))
            .Returns(new User("reader", "Default", "Default"));

        _previousStatic = BaseItem.LibraryManager;
        BaseItem.LibraryManager = LibraryManager.Object;
    }

    public Mock<ILibraryManager> LibraryManager { get; }

    public Mock<IUserManager> UserManager { get; }

    /// <summary>
    /// Adds a library root — a folder with no parent, which is how
    /// <c>BookMapper</c> recognises the library a book belongs to.
    /// </summary>
    public Folder AddLibraryRoot(string name)
    {
        var root = new Folder { Id = Guid.NewGuid(), Name = name };
        Register(root, BaseItemKind.Folder);
        return root;
    }

    /// <summary>
    /// Adds an intermediate folder. Jellyfin's recommended book layout is
    /// <c>Author/Title/file.epub</c>, so an author is usually modelled as a folder
    /// between the library root and the book.
    /// </summary>
    public Folder AddFolder(string name, BaseItem parent)
    {
        var folder = new Folder { Id = Guid.NewGuid(), Name = name, ParentId = parent.Id };
        Register(folder, BaseItemKind.Folder);
        return folder;
    }

    /// <summary>
    /// Adds a book backed by a real (tiny) file, since the service layer rejects
    /// items whose path does not exist on disk.
    /// </summary>
    /// <param name="kind">
    /// The <c>BaseItemKind</c> to index the item under. Defaults to
    /// <c>Book</c>, but a real library also indexes book files as <c>Video</c>
    /// when a comic or PDF was scanned by a non-book library type, and the plugin
    /// has to find those too.
    /// </param>
    public Book AddBook(
        string name,
        BaseItem? parent = null,
        string extension = ".epub",
        string[]? genres = null,
        string[]? studios = null,
        int? year = null,
        DateTime? dateAdded = null,
        string? sortName = null,
        bool visible = true,
        long sizeBytes = 4,
        BaseItemKind kind = BaseItemKind.Book)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(path, new byte[sizeBytes]);

        var book = new Mock<Book> { CallBase = true };
        book.Setup(b => b.IsVisibleStandalone(It.IsAny<User>())).Returns(visible);
        book.Setup(b => b.IsVisible(It.IsAny<User>(), It.IsAny<bool>())).Returns(visible);

        var item = book.Object;
        item.Id = Guid.NewGuid();
        item.Name = name;
        item.SortName = sortName ?? name;
        item.Path = path;
        item.Genres = genres ?? Array.Empty<string>();
        item.Studios = studios ?? Array.Empty<string>();
        item.ProductionYear = year;
        item.DateCreated = dateAdded ?? DateTime.UtcNow;

        if (parent != null)
            item.ParentId = parent.Id;

        Register(item, kind);
        return item;
    }

    /// <summary>
    /// Registers an item that exists in the library but is not a valid book —
    /// used to prove that non-book items are filtered out.
    /// </summary>
    public void RegisterRaw(BaseItem item, BaseItemKind kind) => Register(item, kind);

    private void Register(BaseItem item, BaseItemKind kind)
    {
        _items[item.Id] = item;
        _kinds[item.Id] = kind;
        _queryable.Add(item);
    }

    /// <summary>
    /// Approximates Jellyfin's item query: filters on the item-type and ID
    /// predicates the plugin actually sets, and applies per-user visibility.
    /// </summary>
    private QueryResult<BaseItem> Query(InternalItemsQuery q)
    {
        IEnumerable<BaseItem> results = _queryable;

        if (q.ItemIds is { Length: > 0 })
            results = results.Where(i => q.ItemIds.Contains(i.Id));

        if (q.IncludeItemTypes is { Length: > 0 })
            results = results.Where(i => q.IncludeItemTypes.Contains(_kinds[i.Id]));

        // The plugin passes the user into InternalItemsQuery so that list endpoints
        // are filtered the same way by-ID lookups are.
        if (q.User != null)
            results = results.Where(i => i.IsVisibleStandalone(q.User));

        var list = results.ToList();
        return new QueryResult<BaseItem>(list) { TotalRecordCount = list.Count };
    }

    public void Dispose()
    {
        BaseItem.LibraryManager = _previousStatic!;
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }
}
