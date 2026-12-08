using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using JellyfinBookReader.Dto;
using Xunit;

namespace JellyfinBookReader.Tests.Dto;

/// <summary>
/// The controller is decorated with <c>[ApiController]</c>, so these annotations are
/// what actually turn an oversized or out-of-range payload into a 400 — there is no
/// hand-written guard behind them. If an attribute is dropped the endpoint silently
/// starts accepting the payload, so each limit is asserted directly.
/// </summary>
public class PayloadValidationTests
{
    private static IReadOnlyList<ValidationResult> Validate(object instance)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(
            instance,
            new ValidationContext(instance),
            results,
            validateAllProperties: true);
        return results;
    }

    private static bool IsValid(object instance) => Validate(instance).Count == 0;

    private static bool Rejects(object instance, string member) =>
        Validate(instance).Any(r => r.MemberNames.Contains(member));

    //  Client data

    [Fact]
    public void ClientDataUpdate_AcceptsBlobAtTheLimit()
    {
        var dto = new ClientDataUpdateDto { Data = new string('x', PayloadLimits.ClientDataMaxChars) };

        Assert.True(IsValid(dto));
    }

    [Fact]
    public void ClientDataUpdate_RejectsBlobOverTheLimit()
    {
        var dto = new ClientDataUpdateDto { Data = new string('x', PayloadLimits.ClientDataMaxChars + 1) };

        Assert.True(Rejects(dto, nameof(ClientDataUpdateDto.Data)));
    }

    [Fact]
    public void ClientDataUpdate_AllowsOmittedUpdatedAt()
    {
        // The first push for a book has no prior server state to compare against.
        Assert.True(IsValid(new ClientDataUpdateDto { Data = "{}", UpdatedAt = null }));
    }

    [Fact]
    public void BatchClientDataItem_RejectsBlobOverTheLimit()
    {
        var item = new BatchClientDataItem
        {
            BookId = Guid.NewGuid(),
            Data = new string('x', PayloadLimits.ClientDataMaxChars + 1),
        };

        // The per-item limit has to hold inside a batch too, otherwise the batch
        // endpoint becomes a way around the single-book limit.
        Assert.True(Rejects(item, nameof(BatchClientDataItem.Data)));
    }

    [Fact]
    public void BatchClientDataRequest_AcceptsExactlyTheMaximumItemCount()
    {
        var request = new BatchClientDataRequest
        {
            Updates = Enumerable.Range(0, PayloadLimits.BatchMaxItems)
                .Select(_ => new BatchClientDataItem { BookId = Guid.NewGuid() })
                .ToList(),
        };

        Assert.True(IsValid(request));
    }

    [Fact]
    public void BatchClientDataRequest_RejectsMoreThanTheMaximumItemCount()
    {
        var request = new BatchClientDataRequest
        {
            Updates = Enumerable.Range(0, PayloadLimits.BatchMaxItems + 1)
                .Select(_ => new BatchClientDataItem { BookId = Guid.NewGuid() })
                .ToList(),
        };

        Assert.True(Rejects(request, nameof(BatchClientDataRequest.Updates)));
    }

    //  Progress

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(100)]
    public void ProgressUpdate_AcceptsPercentageWithinRange(double percentage)
    {
        Assert.True(IsValid(new ProgressUpdateDto { Percentage = percentage }));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    // double.MaxValue is a regression guard: with an int-typed Range the attribute
    // coerces via Convert.ToInt32 and throws OverflowException instead of rejecting.
    [InlineData(double.MaxValue)]
    public void ProgressUpdate_RejectsPercentageOutsideRange(double percentage)
    {
        var dto = new ProgressUpdateDto { Percentage = percentage };

        Assert.True(Rejects(dto, nameof(ProgressUpdateDto.Percentage)));
    }

    [Theory]
    [InlineData(nameof(ProgressUpdateDto.CurrentPage))]
    [InlineData(nameof(ProgressUpdateDto.TotalPages))]
    [InlineData(nameof(ProgressUpdateDto.ChapterIndex))]
    [InlineData(nameof(ProgressUpdateDto.PageInChapter))]
    [InlineData(nameof(ProgressUpdateDto.TotalPagesInChapter))]
    public void ProgressUpdate_RejectsNegativeCounters(string property)
    {
        var dto = new ProgressUpdateDto();
        typeof(ProgressUpdateDto).GetProperty(property)!.SetValue(dto, -1);

        Assert.True(Rejects(dto, property));
    }

    [Fact]
    public void ProgressUpdate_AllowsAllCountersToBeOmitted()
    {
        // A text-only client knows its percentage but has no page concept at all.
        Assert.True(IsValid(new ProgressUpdateDto { Percentage = 25 }));
    }

    [Fact]
    public void ProgressUpdate_AcceptsPositionAtTheLimit()
    {
        var dto = new ProgressUpdateDto { Position = new string('c', PayloadLimits.PositionMaxChars) };

        Assert.True(IsValid(dto));
    }

    [Fact]
    public void ProgressUpdate_RejectsPositionOverTheLimit()
    {
        var dto = new ProgressUpdateDto { Position = new string('c', PayloadLimits.PositionMaxChars + 1) };

        Assert.True(Rejects(dto, nameof(ProgressUpdateDto.Position)));
    }

    [Fact]
    public void ProgressUpdate_RejectsChapterTitleOverTheLimit()
    {
        var dto = new ProgressUpdateDto { ChapterTitle = new string('t', PayloadLimits.PositionMaxChars + 1) };

        Assert.True(Rejects(dto, nameof(ProgressUpdateDto.ChapterTitle)));
    }

    [Fact]
    public void BatchProgressItem_EnforcesTheSameLimitsAsTheSingleEndpoint()
    {
        var item = new BatchProgressItem
        {
            BookId = Guid.NewGuid(),
            Percentage = 101,
            CurrentPage = -1,
            Position = new string('c', PayloadLimits.PositionMaxChars + 1),
        };

        Assert.True(Rejects(item, nameof(BatchProgressItem.Percentage)));
        Assert.True(Rejects(item, nameof(BatchProgressItem.CurrentPage)));
        Assert.True(Rejects(item, nameof(BatchProgressItem.Position)));
    }

    [Fact]
    public void BatchProgressItem_RejectsRatherThanThrowsOnAnEnormousPercentage()
    {
        var item = new BatchProgressItem { BookId = Guid.NewGuid(), Percentage = double.MaxValue };

        Assert.True(Rejects(item, nameof(BatchProgressItem.Percentage)));
    }

    [Fact]
    public void BatchProgressRequest_AcceptsExactlyTheMaximumItemCount()
    {
        var request = new BatchProgressRequest
        {
            Updates = Enumerable.Range(0, PayloadLimits.BatchMaxItems)
                .Select(_ => new BatchProgressItem { BookId = Guid.NewGuid() })
                .ToList(),
        };

        Assert.True(IsValid(request));
    }

    [Fact]
    public void BatchProgressRequest_RejectsMoreThanTheMaximumItemCount()
    {
        var request = new BatchProgressRequest
        {
            Updates = Enumerable.Range(0, PayloadLimits.BatchMaxItems + 1)
                .Select(_ => new BatchProgressItem { BookId = Guid.NewGuid() })
                .ToList(),
        };

        Assert.True(Rejects(request, nameof(BatchProgressRequest.Updates)));
    }

    //  Limit coherence

    [Fact]
    public void BatchByteCap_LeavesRoomForAFullBatchOfMaximumSizeBlobs()
    {
        // RequestSizeLimit rejects before model binding, so if the byte cap were
        // smaller than a legal batch, the item limits above would be unreachable
        // and a valid client request would fail with 413 instead of succeeding.
        var worstCase = (long)PayloadLimits.BatchMaxItems * PayloadLimits.ClientDataMaxChars;

        Assert.True(
            PayloadLimits.BatchRequestMaxBytes > worstCase,
            $"Byte cap {PayloadLimits.BatchRequestMaxBytes} must exceed worst-case body {worstCase}.");
    }
}
