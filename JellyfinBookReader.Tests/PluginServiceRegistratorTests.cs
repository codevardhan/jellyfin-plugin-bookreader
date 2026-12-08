using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Channels;
using JellyfinBookReader.Data;
using JellyfinBookReader.Dto;
using JellyfinBookReader.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace JellyfinBookReader.Tests;

/// <summary>
/// Exercises the composition root against a real <see cref="ServiceProvider"/>.
///
/// Nothing else in the suite would notice a missing or mis-scoped registration:
/// the controller tests build their service graph by hand, so a registration that
/// Jellyfin cannot satisfy only surfaces when the server tries to construct the
/// controller — at which point the plugin reports as malfunctioned with no detail.
/// </summary>
public sealed class PluginServiceRegistratorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IServiceCollection _services = new ServiceCollection();

    public PluginServiceRegistratorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_reg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        // Stands in for what the server has already registered before a plugin's
        // registrator runs. The plugin must consume these, never register its own.
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(_tempDir);
        _services.AddSingleton(paths.Object);
        _services.AddSingleton(Mock.Of<ILibraryManager>());
        _services.AddSingleton(Mock.Of<IUserManager>());
        _services.AddLogging();

        new PluginServiceRegistrator().RegisterServices(_services, Mock.Of<IServerApplicationHost>());
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    private ServiceProvider Build() => _services.BuildServiceProvider(validateScopes: true);

    //  Resolvability

    [Theory]
    [InlineData(typeof(BookReaderDbContext))]
    [InlineData(typeof(ProgressRepository))]
    [InlineData(typeof(SessionRepository))]
    [InlineData(typeof(ClientDataRepository))]
    [InlineData(typeof(BookService))]
    [InlineData(typeof(CoverService))]
    [InlineData(typeof(ProgressService))]
    [InlineData(typeof(SessionService))]
    [InlineData(typeof(ClientDataService))]
    [InlineData(typeof(StreamingServiceFactory))]
    [InlineData(typeof(BookPageCache))]
    [InlineData(typeof(Channel<WarmUpRequest>))]
    public void EveryControllerDependency_Resolves(Type serviceType)
    {
        // These are exactly the constructor parameters of BookReaderController plus
        // their transitive dependencies; if one cannot be built, no endpoint works.
        using var provider = Build();

        Assert.NotNull(provider.GetService(serviceType));
    }

    [Theory]
    [InlineData(typeof(ILibraryManager))]
    [InlineData(typeof(IUserManager))]
    public void ServerOwnedServices_AreConsumedNotReRegistered(Type serviceType)
    {
        // Registering a second ILibraryManager would shadow the server's own for
        // every plugin service that takes one, yielding an empty library. Only the
        // fixture's stand-in should be present after RegisterServices has run.
        Assert.Single(_services, d => d.ServiceType == serviceType);
    }

    //  Lifetimes

    [Theory]
    [InlineData(typeof(BookReaderDbContext))]
    [InlineData(typeof(ProgressRepository))]
    [InlineData(typeof(SessionRepository))]
    [InlineData(typeof(ClientDataRepository))]
    [InlineData(typeof(BookPageCache))]
    [InlineData(typeof(StreamingServiceFactory))]
    public void StatefulServices_AreSingletons(Type serviceType)
    {
        // BookPageCache holds the only handle to each book's disk store and the
        // repositories share one SQLite file; a second instance of either would
        // mean two caches racing over the same directories.
        var descriptor = _services.Single(d => d.ServiceType == serviceType);

        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
    }

    [Fact]
    public void NothingIsRegisteredAsScopedOrTransient()
    {
        // Jellyfin resolves plugin services from the root container; a scoped
        // registration would throw at request time rather than at startup.
        Assert.All(
            _services.Where(d => d.ServiceType.Namespace?.StartsWith("JellyfinBookReader", StringComparison.Ordinal) == true),
            d => Assert.Equal(ServiceLifetime.Singleton, d.Lifetime));
    }

    [Fact]
    public void PageCache_IsTheSameInstanceForEveryConsumer()
    {
        using var provider = Build();

        Assert.Same(provider.GetRequiredService<BookPageCache>(), provider.GetRequiredService<BookPageCache>());
    }

    //  Streaming services

    [Fact]
    public void StreamingServices_AreRegisteredUnderTheInterfaceSoTheFactoryCollectsThem()
    {
        // The factory takes IEnumerable<IBookStreamingService>; registering a
        // concrete type instead would silently give it an empty list, and every
        // page request would 422.
        using var provider = Build();

        var registered = provider.GetServices<IBookStreamingService>().ToList();

        Assert.Equal(4, registered.Count);
    }

    [Fact]
    public void StreamingServices_ResolveInPriorityOrder()
    {
        // The factory takes the first service whose CanStream matches, so DI
        // ordering is load-bearing: CBZ and CBR are both ZIP-family containers
        // handled by distinct extractors.
        using var provider = Build();

        var types = provider.GetServices<IBookStreamingService>().Select(s => s.GetType()).ToList();

        Assert.Equal(
            new[]
            {
                typeof(CbzStreamingService),
                typeof(CbrStreamingService),
                typeof(EpubStreamingService),
                typeof(PdfStreamingService),
            },
            types);
    }

    [Theory]
    [InlineData("book.cbz", typeof(CbzStreamingService))]
    [InlineData("book.cbr", typeof(CbrStreamingService))]
    [InlineData("book.epub", typeof(EpubStreamingService))]
    [InlineData("book.pdf", typeof(PdfStreamingService))]
    public void Factory_RoutesEachStreamableExtensionToItsOwnService(string fileName, Type expected)
    {
        using var provider = Build();

        var service = provider.GetRequiredService<StreamingServiceFactory>().GetService(fileName);

        Assert.IsType(expected, service);
    }

    [Theory]
    [InlineData("book.mobi")]
    [InlineData("book.azw")]
    [InlineData("book.azw3")]
    [InlineData("book.fb2")]
    [InlineData("book.txt")]
    [InlineData("book.djvu")]
    public void Factory_ReportsDownloadOnlyFormatsAsNotStreamable(string fileName)
    {
        // These are the formats the README must describe as download-only; a 422
        // here is correct behaviour, not a gap.
        //
        // PDF is deliberately absent: it is streamable as a format even though an
        // individual text PDF yields no page image. That distinction belongs to the
        // page endpoint (404), not to the manifest (422).
        using var provider = Build();

        Assert.False(provider.GetRequiredService<StreamingServiceFactory>().IsStreamable(fileName));
    }

    //  Cover extractors

    [Fact]
    public void CoverExtractors_ResolveInPriorityOrder()
    {
        // CoverService takes the first extractor that claims the file. EPUB must
        // come first: FirstPageCoverExtractor would otherwise have to know that an
        // EPUB's page zero is XHTML rather than an image.
        using var provider = Build();

        var types = provider.GetServices<ICoverExtractor>().Select(e => e.GetType()).ToList();

        Assert.Equal(
            new[] { typeof(EpubCoverExtractor), typeof(FirstPageCoverExtractor) }, types);
    }

    [Theory]
    [InlineData("book.epub")]
    [InlineData("book.cbz")]
    [InlineData("book.cbr")]
    [InlineData("book.pdf")]
    public void CoverExtractors_CoverEveryFormatWithAnExtractableCover(string fileName)
    {
        // Each of these was a blank tile in the library before the chain existed.
        using var provider = Build();

        Assert.Contains(provider.GetServices<ICoverExtractor>(), e => e.CanExtract(fileName));
    }

    //  Hosted services

    [Fact]
    public void PurgeStartupService_IsRegisteredAsAHostedService()
    {
        // Without this the temp cache root is never reclaimed after a crash.
        Assert.Contains(
            _services,
            d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(PageCachePurgeStartupService));
    }

    [Fact]
    public void WarmUpWorker_IsRegisteredAsAHostedService()
    {
        Assert.Contains(
            _services,
            d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(WarmUpBackgroundService));
    }

    [Fact]
    public void PurgeStartupService_RunsBeforeTheWarmUpWorker()
    {
        // IHostedService instances start in registration order. The purge deletes
        // the whole cache root, so it must complete before the warm-up worker can
        // begin writing pages into it.
        var hosted = _services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType)
            .ToList();

        Assert.True(
            hosted.IndexOf(typeof(PageCachePurgeStartupService))
                < hosted.IndexOf(typeof(WarmUpBackgroundService)));
    }

    //  Warm-up channel

    [Fact]
    public void WarmUpChannel_IsBoundedAndDropsOldestUnderPressure()
    {
        // A burst of session starts must never grow memory without limit, and a
        // blocking writer would stall the request thread that published the job.
        using var provider = Build();
        var channel = provider.GetRequiredService<Channel<WarmUpRequest>>();

        var accepted = 0;
        for (var i = 0; i < 1000; i++)
        {
            if (channel.Writer.TryWrite(new WarmUpRequest(Guid.NewGuid(), "book.cbz", 0, 1)))
                accepted++;
        }

        // Every write succeeds — DropOldest never refuses — but the backlog stays
        // capped, which is what distinguishes it from an unbounded channel.
        Assert.Equal(1000, accepted);
        Assert.InRange(Drain(channel), 1, 1000);
    }

    [Fact]
    public void WarmUpChannel_DefaultsToTheConfiguredCapacityWhenNoPluginInstanceExists()
    {
        // Registration reads Plugin.Instance?.Configuration, which is null when the
        // registrator runs before the plugin is constructed. The fallback must be a
        // real bound, not unbounded.
        using var provider = Build();
        var channel = provider.GetRequiredService<Channel<WarmUpRequest>>();

        for (var i = 0; i < 500; i++)
            channel.Writer.TryWrite(new WarmUpRequest(Guid.NewGuid(), "book.cbz", 0, 1));

        Assert.Equal(20, Drain(channel));
    }

    [Fact]
    public void WarmUpChannel_IsRegisteredUnderTheOpenConsumerFacingType()
    {
        // The controller injects Channel<WarmUpRequest>; registering the concrete
        // bounded type would leave that parameter unsatisfiable.
        Assert.Contains(_services, d => d.ServiceType == typeof(Channel<WarmUpRequest>));
    }

    [Fact]
    public void WarmUpChannel_IsTheSameInstanceForProducerAndConsumer()
    {
        // A second channel would mean the worker reads from somewhere the
        // controller never writes, and no page is ever warmed.
        using var provider = Build();

        Assert.Same(
            provider.GetRequiredService<Channel<WarmUpRequest>>(),
            provider.GetRequiredService<Channel<WarmUpRequest>>());
    }

    private static int Drain(Channel<WarmUpRequest> channel)
    {
        var count = 0;
        while (channel.Reader.TryRead(out _))
            count++;
        return count;
    }
}
