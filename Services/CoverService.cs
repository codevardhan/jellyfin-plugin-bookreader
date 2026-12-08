using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace JellyfinBookReader.Services;

/// <summary>
/// Resolves a book's cover image.
///
/// Fallback chain: Jellyfin's own image cache first (a cover fetched by a metadata
/// provider is better than anything extracted from the file, and is what the rest
/// of the UI already shows), then the first registered
/// <see cref="ICoverExtractor"/> that claims the format.
/// </summary>
public class CoverService
{
    private readonly IReadOnlyList<ICoverExtractor> _extractors;
    private readonly ILogger<CoverService> _logger;

    public CoverService(IEnumerable<ICoverExtractor> extractors, ILogger<CoverService> logger)
    {
        _extractors = extractors.ToList();
        _logger = logger;
    }

    /// <summary>
    /// Try to get a cover image. Returns (stream, contentType) or (null, null).
    /// </summary>
    public async Task<(Stream? Stream, string? ContentType)> GetCoverAsync(
        BaseItem item, CancellationToken ct = default)
    {
        var imageInfo = item.GetImageInfo(ImageType.Primary, 0);

        // The image record outlives the cached file when Jellyfin prunes it, so the
        // File.Exists check is what keeps a stale row from 404-ing the endpoint.
        if (imageInfo != null && File.Exists(imageInfo.Path))
        {
            return (File.OpenRead(imageInfo.Path), MimeForExtension(imageInfo.Path));
        }

        if (string.IsNullOrEmpty(item.Path))
        {
            // A library entry can outlive its file.
            return (null, null);
        }

        var extractor = _extractors.FirstOrDefault(e => e.CanExtract(item.Path));
        if (extractor == null)
        {
            _logger.LogDebug("No cover extractor for {Path}", item.Path);
            return (null, null);
        }

        return await extractor.ExtractAsync(item.Path, ct).ConfigureAwait(false);
    }

    private static string MimeForExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/jpeg",
        };
}
