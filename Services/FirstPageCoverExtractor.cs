using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace JellyfinBookReader.Services;

/// <summary>
/// Extracts a cover by taking page zero from the format's streaming service.
///
/// For a comic or a scanned PDF the cover *is* the first page, so delegating to
/// <see cref="StreamingServiceFactory"/> avoids a second copy of the archive
/// enumeration, RAR handling and MIME mapping that the streaming services already
/// get right — and means a newly added paged format gets covers for free.
/// </summary>
public class FirstPageCoverExtractor : ICoverExtractor
{
    /// <summary>
    /// Formats whose page zero is an image.
    ///
    /// Deliberately an allow-list rather than "anything the factory can stream":
    /// EpubStreamingService streams chapters, so an EPUB's page zero is XHTML and
    /// would be served to the client under an image content type.
    /// </summary>
    private static readonly HashSet<string> PageImageFormats =
        new(StringComparer.OrdinalIgnoreCase) { ".cbz", ".cbr", ".pdf" };

    private readonly StreamingServiceFactory _factory;
    private readonly ILogger<FirstPageCoverExtractor> _logger;

    public FirstPageCoverExtractor(
        StreamingServiceFactory factory, ILogger<FirstPageCoverExtractor> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public bool CanExtract(string filePath) =>
        PageImageFormats.Contains(Path.GetExtension(filePath));

    public async Task<(Stream? Stream, string? ContentType)> ExtractAsync(
        string filePath, CancellationToken ct = default)
    {
        var service = _factory.GetService(filePath);
        if (service == null)
        {
            // Reachable when a format is listed above but its streaming service is
            // not registered — degrade to "no cover" rather than throwing.
            _logger.LogDebug("No streaming service for cover extraction: {Path}", filePath);
            return (null, null);
        }

        return await service.GetPageAsync(filePath, 0, ct).ConfigureAwait(false);
    }
}
