using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace JellyfinBookReader.Services;

/// <summary>
/// Contract for format-specific cover extraction.
///
/// Implementations are tried in registration order by <see cref="CoverService"/>,
/// and the first one that claims the file wins. Ordering is load-bearing: see
/// <see cref="FirstPageCoverExtractor"/> for why EPUB must be claimed first.
/// </summary>
public interface ICoverExtractor
{
    /// <summary>Returns true if this implementation handles the given file path.</summary>
    bool CanExtract(string filePath);

    /// <summary>
    /// Extracts the cover image, or returns (null, null) when the file declares no
    /// cover or cannot be read. A missing cover is a normal outcome, not an error.
    /// Caller is responsible for disposing the returned stream.
    /// </summary>
    Task<(Stream? Stream, string? ContentType)> ExtractAsync(
        string filePath, CancellationToken ct = default);
}
