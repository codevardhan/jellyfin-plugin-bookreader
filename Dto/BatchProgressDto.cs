using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace JellyfinBookReader.Dto;

/// <summary>
/// Request body for PUT /api/BookReader/progress/batch
/// </summary>
public class BatchProgressRequest
{
    [MaxLength(PayloadLimits.BatchMaxItems)]
    [JsonPropertyName("updates")]
    public List<BatchProgressItem> Updates { get; set; } = new();
}

public class BatchProgressItem
{
    [JsonPropertyName("bookId")]
    public Guid BookId { get; set; }

    // Tier 1

    // Double literals: see the note on ProgressUpdateDto.Percentage.
    [Range(0.0, 100.0)]
    [JsonPropertyName("percentage")]
    public double Percentage { get; set; }

    [JsonPropertyName("isFinished")]
    public bool IsFinished { get; set; }

    [MaxLength(PayloadLimits.PositionMaxChars)]
    [JsonPropertyName("position")]
    public string? Position { get; set; }

    // Tier 2

    [Range(0, int.MaxValue)]
    [JsonPropertyName("currentPage")]
    public int? CurrentPage { get; set; }

    [Range(0, int.MaxValue)]
    [JsonPropertyName("totalPages")]
    public int? TotalPages { get; set; }

    // Tier 3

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

    [JsonPropertyName("lastReadAt")]
    public DateTime? LastReadAt { get; set; }
}

/// <summary>
/// Response for PUT /api/BookReader/progress/batch
/// </summary>
public class BatchProgressResponse
{
    [JsonPropertyName("results")]
    public List<BatchProgressResult> Results { get; set; } = new();
}

public class BatchProgressResult
{
    [JsonPropertyName("bookId")]
    public Guid BookId { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("serverProgress")]
    public ProgressDto? ServerProgress { get; set; }
}
