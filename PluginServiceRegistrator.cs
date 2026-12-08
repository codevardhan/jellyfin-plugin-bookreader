using System.Threading.Channels;
using JellyfinBookReader.Data;
using JellyfinBookReader.Dto;
using JellyfinBookReader.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace JellyfinBookReader;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(
        IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Data layer (unchanged)
        serviceCollection.AddSingleton<BookReaderDbContext>();
        serviceCollection.AddSingleton<ProgressRepository>();
        serviceCollection.AddSingleton<SessionRepository>();
        serviceCollection.AddSingleton<ClientDataRepository>();

        // Existing services (unchanged)
        serviceCollection.AddSingleton<BookService>();
        serviceCollection.AddSingleton<CoverService>();
        serviceCollection.AddSingleton<ProgressService>();
        serviceCollection.AddSingleton<SessionService>();
        serviceCollection.AddSingleton<ClientDataService>();

        // Streaming services
        // Registered as IBookStreamingService so IEnumerable<IBookStreamingService>
        // injection into StreamingServiceFactory works automatically.
        // Resolution order here determines priority in the factory.
        serviceCollection.AddSingleton<IBookStreamingService, CbzStreamingService>();
        serviceCollection.AddSingleton<IBookStreamingService, CbrStreamingService>();
        serviceCollection.AddSingleton<IBookStreamingService, EpubStreamingService>();

        // Last because it is the only one that can return nothing for a file it
        // claims: a text PDF has no embedded page image. Nothing else handles .pdf,
        // so position is cosmetic today, but it keeps the "most reliable first"
        // ordering honest.
        serviceCollection.AddSingleton<IBookStreamingService, PdfStreamingService>();
        serviceCollection.AddSingleton<StreamingServiceFactory>();

        // Cover extractors
        // Order is priority. EPUB must come first: its cover is declared in the
        // package metadata, whereas FirstPageCoverExtractor would have no way to
        // know that an EPUB's page zero is XHTML rather than an image.
        serviceCollection.AddSingleton<ICoverExtractor, EpubCoverExtractor>();
        serviceCollection.AddSingleton<ICoverExtractor, FirstPageCoverExtractor>();

        // Adaptive page cache
        serviceCollection.AddSingleton<BookPageCache>();

        // Must run before any page is served — clears directories orphaned by a
        // previous run, which are otherwise never reclaimed.
        serviceCollection.AddHostedService<PageCachePurgeStartupService>();

        // Warm-up channel
        // Bounded with DropOldest so a burst of session starts never grows memory
        // unboundedly. Capacity is read from config at registration time.
        var capacity = Plugin.Instance?.Configuration?.WarmUpChannelCapacity ?? 20;
        var channel = Channel.CreateBounded<WarmUpRequest>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = false,
                SingleReader = true,
            });
        serviceCollection.AddSingleton(channel);

        // Background warm-up worker
        serviceCollection.AddHostedService<WarmUpBackgroundService>();
    }
}
