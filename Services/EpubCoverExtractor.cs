using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace JellyfinBookReader.Services;

/// <summary>
/// Extracts an EPUB cover by following the package metadata.
///
/// Unlike a comic, an EPUB's cover is declared rather than positional — the first
/// document in the spine is usually a title page, not an image — so this walks
/// container.xml to the OPF and then tries the three conventions in the wild, in
/// descending order of how explicit they are.
/// </summary>
public class EpubCoverExtractor : ICoverExtractor
{
    private readonly ILogger<EpubCoverExtractor> _logger;

    public EpubCoverExtractor(ILogger<EpubCoverExtractor> logger)
    {
        _logger = logger;
    }

    public bool CanExtract(string filePath) =>
        Path.GetExtension(filePath).Equals(".epub", StringComparison.OrdinalIgnoreCase);

    public async Task<(Stream? Stream, string? ContentType)> ExtractAsync(
        string filePath, CancellationToken ct = default)
    {
        try
        {
            using var zip = await ZipFile.OpenReadAsync(filePath, ct).ConfigureAwait(false);

            // Find the OPF file via container.xml
            var containerEntry = zip.GetEntry("META-INF/container.xml");
            if (containerEntry == null) return (null, null);

            string opfPath;
            using (var containerStream = await containerEntry.OpenAsync(ct).ConfigureAwait(false))
            {
                var containerDoc = await XDocument.LoadAsync(containerStream, LoadOptions.None, ct).ConfigureAwait(false);
                XNamespace ns = "urn:oasis:names:tc:opendocument:xmlns:container";
                opfPath = containerDoc.Descendants(ns + "rootfile")
                    .FirstOrDefault()?.Attribute("full-path")?.Value ?? string.Empty;
            }

            if (string.IsNullOrEmpty(opfPath)) return (null, null);

            // Parse the OPF to find the cover image
            var opfEntry = zip.GetEntry(opfPath);
            if (opfEntry == null) return (null, null);

            string? coverHref = null;
            var opfDir = Path.GetDirectoryName(opfPath)?.Replace('\\', '/') ?? string.Empty;

            using (var opfStream = await opfEntry.OpenAsync(ct).ConfigureAwait(false))
            {
                var opfDoc = await XDocument.LoadAsync(opfStream, LoadOptions.None, ct).ConfigureAwait(false);
                XNamespace opfNs = "http://www.idpf.org/2007/opf";

                // Strategy 1: <meta name="cover" content="cover-image-id"/>
                var coverMeta = opfDoc.Descendants(opfNs + "meta")
                    .FirstOrDefault(m => m.Attribute("name")?.Value == "cover");
                if (coverMeta != null)
                {
                    var coverId = coverMeta.Attribute("content")?.Value;
                    coverHref = opfDoc.Descendants(opfNs + "item")
                        .FirstOrDefault(i => i.Attribute("id")?.Value == coverId)
                        ?.Attribute("href")?.Value;
                }

                // Strategy 2: item with properties="cover-image"
                coverHref ??= opfDoc.Descendants(opfNs + "item")
                    .FirstOrDefault(i => i.Attribute("properties")?.Value?
                        .Contains("cover-image", StringComparison.Ordinal) == true)
                    ?.Attribute("href")?.Value;

                // Strategy 3: item with id containing "cover" and an image media type
                coverHref ??= opfDoc.Descendants(opfNs + "item")
                    .FirstOrDefault(i =>
                        (i.Attribute("id")?.Value?.Contains("cover", StringComparison.OrdinalIgnoreCase) == true) &&
                        (i.Attribute("media-type")?.Value?
                            .StartsWith("image/", StringComparison.Ordinal) == true))
                    ?.Attribute("href")?.Value;
            }

            if (string.IsNullOrEmpty(coverHref)) return (null, null);

            // Resolve relative path
            var coverPath = string.IsNullOrEmpty(opfDir) ? coverHref : $"{opfDir}/{coverHref}";
            coverPath = coverPath.Replace('\\', '/');

            var coverEntry = zip.GetEntry(coverPath);
            if (coverEntry == null) return (null, null);

            // Copy to a MemoryStream so we can close the zip
            var ms = new MemoryStream();
            using (var coverStream = await coverEntry.OpenAsync(ct).ConfigureAwait(false))
            {
                await coverStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            }

            ms.Position = 0;

            var contentType = Path.GetExtension(coverHref).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };

            return (ms, contentType);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to extract cover from epub: {Path}", filePath);
            return (null, null);
        }
    }
}
