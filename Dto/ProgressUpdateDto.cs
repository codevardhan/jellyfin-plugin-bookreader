using System;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace JellyfinBookReader.Dto;

/// <summary>
/// Request body for PUT /api/BookReader/books/{id}/progress.
/// Same field set as ProgressDto, plus optional lastReadAt for conflict detection.
/// </summary>
public class ProgressUpdateDto
{
    // Tier 1: Universal

    // Double literals on purpose: the int overload makes RangeAttribute coerce the
    // value with Convert.ToInt32, which throws OverflowException (surfacing as a 500)
    // instead of failing validation when a client sends an absurdly large number.
    [Range(0.0, 100.0)]
    [JsonPropertyName("percentage")]
    public double Percentage { get; set; }

    [JsonPropertyName("isFinished")]
    public bool IsFinished { get; set; }

    [MaxLength(PayloadLimits.PositionMaxChars)]
    [JsonPropertyName("position")]
    public string? Position { get; set; }

    // Tier 2: Page position

    [Range(0, int.MaxValue)]
    [JsonPropertyName("currentPage")]
    public int? CurrentPage { get; set; }

    [Range(0, int.MaxValue)]
    [JsonPropertyName("totalPages")]
    public int? TotalPages { get; set; }

    // Tier 3: Chapter info (EPUB / FB2)

    [Range(0, int.MaxValue)]
    [JsonPropertyName("chapterIndex")]
    public int? ChapterIndex { get; set; }

    [MaxLength(PayloadLimits.PositionMaxChars)]
    [JsonPropertyName("chapterTitle")]
    public string? ChapterTitle { get; set; }

    [Range(0, int.MaxValue)]
    [JsonPropertyName("pageInChapter")]
    public int? PageInChapter { get; set; }

    [Range(0, int.MaxValue)]
    [JsonPropertyName("totalPagesInChapter")]
    public int? TotalPagesInChapter { get; set; }

    // Sync

    /// <summary>
    /// Optional. Used for offline sync conflict detection.
    /// If provided and older than server's value, the update is rejected as a conflict.
    /// </summary>
    [JsonPropertyName("lastReadAt")]
    public DateTime? LastReadAt { get; set; }
}
