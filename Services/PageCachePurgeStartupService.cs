using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace JellyfinBookReader.Services;

/// <summary>
/// Clears disk page caches left behind by a previous run.
///
/// Exists as a hosted service purely to get a once-per-server-start hook:
/// <see cref="DiskPageCacheStore"/> directories are only evicted on an explicit
/// session end, so a crash, a restart, or a client that just closes leaks its
/// directory forever. Nothing in those directories is useful after a restart —
/// the in-process registry that knows which pages they hold is gone.
/// </summary>
public sealed class PageCachePurgeStartupService : IHostedService
{
    private readonly BookPageCache _cache;

    public PageCachePurgeStartupService(BookPageCache cache)
    {
        _cache = cache;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cache.PurgeOrphanedCaches();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
