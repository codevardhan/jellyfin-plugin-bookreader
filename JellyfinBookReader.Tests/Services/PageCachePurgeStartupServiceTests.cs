using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JellyfinBookReader.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JellyfinBookReader.Tests.Services;

/// <summary>
/// <see cref="DiskPageCacheStore.CacheRoot"/> is a single process-wide directory and
/// the purge deletes all of it, so anything that touches a disk store has to be
/// serialized against these tests.
/// </summary>
[CollectionDefinition(DiskCacheRootCollection.Name, DisableParallelization = true)]
public class DiskCacheRootCollection
{
    public const string Name = "DiskPageCacheRoot";
}

[Collection(DiskCacheRootCollection.Name)]
public class PageCachePurgeStartupServiceTests
{
    private static PageCachePurgeStartupService MakeService() =>
        new(new BookPageCache(NullLogger<BookPageCache>.Instance));

    [Fact]
    public async Task StartAsync_DeletesDirectoriesLeftByAPreviousRun()
    {
        var orphan = Path.Combine(DiskPageCacheStore.CacheRoot, $"{Guid.NewGuid():N}");
        Directory.CreateDirectory(orphan);
        await File.WriteAllBytesAsync(Path.Combine(orphan, "0.bin"), new byte[] { 1 });

        await MakeService().StartAsync(CancellationToken.None);

        Assert.False(Directory.Exists(orphan));
    }

    [Fact]
    public async Task StartAsync_SucceedsWhenThereIsNothingToPurge()
    {
        await MakeService().StartAsync(CancellationToken.None);

        // Running twice must be harmless: the root no longer exists after the first pass.
        await MakeService().StartAsync(CancellationToken.None);

        Assert.False(Directory.Exists(DiskPageCacheStore.CacheRoot));
    }

    [Fact]
    public async Task StartAsync_LeavesTheRootRecreatableForTheNextStore()
    {
        await MakeService().StartAsync(CancellationToken.None);

        var bookId = Guid.NewGuid();
        using var store = new DiskPageCacheStore(bookId);
        store.Set(0, new byte[] { 7 }, "image/jpeg");

        Assert.True(store.HasPage(0));
    }

    [Fact]
    public async Task StopAsync_DoesNotPurge()
    {
        var service = MakeService();
        var bookId = Guid.NewGuid();
        using var store = new DiskPageCacheStore(bookId);
        store.Set(0, new byte[] { 7 }, "image/jpeg");

        // Shutdown must not destroy a cache the next start would otherwise clean up
        // anyway — a purge here would also race with in-flight page requests.
        await service.StopAsync(CancellationToken.None);

        Assert.True(store.HasPage(0));
    }

    [Fact]
    public void CacheRoot_IsScopedToThisPlugin()
    {
        // The purge is a recursive delete of this path, so it must never widen to
        // something like the bare temp directory.
        Assert.EndsWith("jellyfin-bookreader", DiskPageCacheStore.CacheRoot, StringComparison.Ordinal);
        Assert.StartsWith(Path.GetTempPath(), DiskPageCacheStore.CacheRoot, StringComparison.Ordinal);
    }
}
