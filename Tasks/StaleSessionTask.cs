using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JellyfinBookReader.Services;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace JellyfinBookReader.Tasks;

public class StaleSessionTask : IScheduledTask
{
    private readonly SessionService _sessionService;
    private readonly BookPageCache _pageCache;
    private readonly ILogger<StaleSessionTask> _logger;

    public StaleSessionTask(
        SessionService sessionService,
        BookPageCache pageCache,
        ILogger<StaleSessionTask> logger)
    {
        _sessionService = sessionService;
        _pageCache = pageCache;
        _logger = logger;
    }

    public string Name => "Close Stale Reading Sessions";

    public string Key => "BookReaderStaleSessionCleanup";

    public string Description =>
        "Automatically closes reading sessions that haven't received a heartbeat within the configured timeout.";

    public string Category => "Book Reader";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var timeout = Plugin.Instance?.Configuration?.StaleSessionTimeoutMinutes ?? 30;

        _logger.LogDebug("Running stale session cleanup with {Timeout} minute timeout.", timeout);

        var sweep = _sessionService.CloseStaleSessionsGlobal(timeout);

        // Clients that close without calling /sessions/end leave their page cache
        // behind. The startup purge only catches these on restart, so reap them here
        // too — but only for books with no remaining open session.
        foreach (var bookId in sweep.IdleBookIds)
            _pageCache.Evict(bookId);

        _logger.LogInformation(
            "Stale session cleanup complete. Closed {Count} sessions, evicted {Evicted} page caches.",
            sweep.ClosedCount,
            sweep.IdleBookIds.Count);
        progress.Report(100);

        return Task.CompletedTask;
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromMinutes(15).Ticks,
            }
        };
    }
}
