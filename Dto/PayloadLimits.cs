namespace JellyfinBookReader.Dto;

/// <summary>
/// Size limits for client-supplied payloads. These exist to stop a single request
/// writing an unbounded amount of data into the plugin's SQLite file — the batch
/// endpoints multiply whatever a single item is allowed to carry.
/// </summary>
public static class PayloadLimits
{
    /// <summary>Maximum length of an opaque client-data blob, in characters.</summary>
    public const int ClientDataMaxChars = 256 * 1024;

    /// <summary>Maximum length of a reading-position string (CFI, locator, etc.).</summary>
    public const int PositionMaxChars = 4 * 1024;

    /// <summary>Maximum number of items accepted by either batch endpoint.</summary>
    public const int BatchMaxItems = 100;

    /// <summary>
    /// Hard cap on the raw body of a batch request, in bytes. Sized to allow a full
    /// batch of maximum-size blobs plus JSON framing overhead.
    /// </summary>
    public const int BatchRequestMaxBytes = 32 * 1024 * 1024;
}
