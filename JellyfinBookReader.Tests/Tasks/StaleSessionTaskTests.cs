using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JellyfinBookReader.Data;
using JellyfinBookReader.Services;
using JellyfinBookReader.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace JellyfinBookReader.Tests.Tasks;

/// <summary>
/// The task is the only thing that reclaims disk caches for clients that disappear
/// without calling /sessions/end, so it is exercised end to end over a real database
/// and a real cache rather than with a mocked service.
/// </summary>
public class StaleSessionTaskTests : IDisposable
{
    private readonly TestDbFixture _fixture = new();
    private readonly SessionRepository _repo;
    private readonly BookPageCache _cache;
    private readonly StaleSessionTask _task;
    private readonly string _tempDir;

    private static readonly Guid User1 = Guid.NewGuid();
    private static readonly Guid User2 = Guid.NewGuid();

    public StaleSessionTaskTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_stale_task_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _repo = new SessionRepository(_fixture.DbContext, NullLogger<SessionRepository>.Instance);
        var sessionService = new SessionService(
            _repo,
            new ProgressRepository(_fixture.DbContext, NullLogger<ProgressRepository>.Instance),
            new Mock<ILibraryManager>().Object,
            NullLogger<SessionService>.Instance);

        _cache = new BookPageCache(NullLogger<BookPageCache>.Instance);
        _task = new StaleSessionTask(sessionService, _cache, NullLogger<StaleSessionTask>.Instance);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Pushes a session's last heartbeat into the past; the sweep's cutoff is
    /// relative to now, so there is no other way to make a session look stale.
    /// </summary>
    private void Backdate(string sessionId, int minutesAgo)
    {
        using var conn = _fixture.GetConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE ReadingSessions SET LastHeartbeatAt = @t, StartedAt = @t WHERE Id = @id";
        cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.AddMinutes(-minutesAgo).ToString("o"));
        cmd.Parameters.AddWithValue("@id", sessionId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// A heartbeat only lands on an open session, so a <c>false</c> return is the
    /// repository's way of saying the session has been closed.
    /// </summary>
    private bool IsOpen(string sessionId) => _repo.Heartbeat(sessionId);

    /// <summary>Seeds a cached page so eviction is observable.</summary>
    private void CachePage(Guid bookId, int page = 0)
    {
        var path = Path.Combine(_tempDir, $"{bookId:N}.cbz");
        File.WriteAllBytes(path, new byte[4]);
        _cache.Set(bookId, path, page, new byte[] { 1, 2, 3 }, "image/jpeg");
    }

    private Task Run() => _task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

    [Fact]
    public async Task Execute_ClosesStaleSessions()
    {
        var book = Guid.NewGuid();
        var (sessionId, _) = _repo.StartSession(User1, book);
        Backdate(sessionId, 120);

        await Run();

        Assert.False(IsOpen(sessionId));
    }

    [Fact]
    public async Task Execute_LeavesLiveSessionsAlone()
    {
        var (sessionId, _) = _repo.StartSession(User1, Guid.NewGuid());

        await Run();

        Assert.True(IsOpen(sessionId));
    }

    [Fact]
    public async Task Execute_EvictsThePageCacheOfAnAbandonedBook()
    {
        var book = Guid.NewGuid();
        var (sessionId, _) = _repo.StartSession(User1, book);
        Backdate(sessionId, 120);
        CachePage(book);

        await Run();

        Assert.False(_cache.HasPage(book, 0));
    }

    [Fact]
    public async Task Execute_KeepsThePageCache_WhileAnotherReaderStillHasTheBookOpen()
    {
        var book = Guid.NewGuid();
        var (staleSession, _) = _repo.StartSession(User1, book);
        _repo.StartSession(User2, book);
        Backdate(staleSession, 120);
        CachePage(book);

        await Run();

        // Evicting here would make the surviving reader re-extract every page.
        Assert.True(_cache.HasPage(book, 0));
        Assert.False(IsOpen(staleSession));
    }

    [Fact]
    public async Task Execute_DoesNotTouchCachesOfBooksWithNoStaleSession()
    {
        var stale = Guid.NewGuid();
        var active = Guid.NewGuid();
        var (staleSession, _) = _repo.StartSession(User1, stale);
        _repo.StartSession(User2, active);
        Backdate(staleSession, 120);
        CachePage(stale);
        CachePage(active);

        await Run();

        Assert.False(_cache.HasPage(stale, 0));
        Assert.True(_cache.HasPage(active, 0));
    }

    [Fact]
    public async Task Execute_IsANoOpOnAnEmptyDatabase()
    {
        await Run();

        Assert.Empty(_repo.GetSessionsForUser(User1));
    }

    [Fact]
    public async Task Execute_ReportsCompletion()
    {
        double reported = 0;
        await _task.ExecuteAsync(new Progress<double>(p => reported = p), CancellationToken.None);

        // Progress<T> marshals through the sync context; poll briefly rather than
        // assuming the callback has already run.
        for (var i = 0; i < 50 && reported == 0; i++)
            await Task.Delay(10);

        Assert.Equal(100, reported);
    }

    [Fact]
    public void DefaultTrigger_RunsOnAnIntervalWellInsideTheDefaultTimeout()
    {
        var trigger = Assert.Single(_task.GetDefaultTriggers());

        Assert.Equal(TaskTriggerInfoType.IntervalTrigger, trigger.Type);

        // A sweep interval longer than the staleness timeout would let sessions sit
        // closed-but-unreported for an arbitrarily long time.
        var interval = TimeSpan.FromTicks(trigger.IntervalTicks!.Value);
        Assert.True(interval < TimeSpan.FromMinutes(30), $"Interval {interval} is too coarse.");
    }

    [Fact]
    public void Metadata_IsStableForJellyfinsScheduledTaskRegistry()
    {
        // Key is persisted by the server against the task's last-run state, so it is
        // effectively public API — renaming it silently resets the schedule.
        Assert.Equal("BookReaderStaleSessionCleanup", _task.Key);
        Assert.False(string.IsNullOrWhiteSpace(_task.Name));
        Assert.False(string.IsNullOrWhiteSpace(_task.Description));
        Assert.False(string.IsNullOrWhiteSpace(_task.Category));
    }
}
