// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ResolvedPrefixTrackerTests
{
    [Theory]
    [InlineData(42L, 42L)]
    [InlineData(0L, 0L)]
    [InlineData(-1L, -1L)] // Offset.End
    [InlineData(-2L, -1001L)] // Offset.Beginning
    [InlineData(-1001L, -1001L)] // Offset.Unset
    [InlineData(-2005L, -1001L)] // Relative to the end
    public void Prefix_ShouldReturnStartOffset_WhenNothingIsPolled(long startOffset, long expectedOffset)
    {
        ResolvedPrefixTracker tracker = new(startOffset);

        tracker.StartOffset.Value.ShouldBe(expectedOffset);
        tracker.Prefix.Value.ShouldBe(expectedOffset);
        tracker.IsPolled.ShouldBeFalse();
    }

    [Fact]
    public void Prefix_ShouldReturnFirstUnresolvedOffset()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11, 13);
        tracker.Resolve(11);

        tracker.Prefix.Value.ShouldBe(10);

        tracker.Resolve(10);

        tracker.Prefix.Value.ShouldBe(13);
    }

    // A stopping consumer drops the first records without tracking them, and must start again from them
    [Fact]
    public void Prefix_ShouldReturnStartOffset_UntilFirstRecordIsResolved()
    {
        ResolvedPrefixTracker tracker = CreateTracker(5, 10, 11);
        tracker.Resolve(11);

        tracker.Prefix.Value.ShouldBe(5);
        tracker.RestartOffset.ShouldBe(new Offset(5));

        tracker.Resolve(10);

        tracker.Prefix.Value.ShouldBe(12);
        tracker.RestartOffset.ShouldBeNull();
    }

    [Fact]
    public void Prefix_ShouldReturnOffsetAfterLastTrackedOne_WhenAllAreResolved()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 13);
        tracker.Resolve(13);
        tracker.Resolve(10);

        tracker.Prefix.Value.ShouldBe(14);
    }

    [Fact]
    public void Prefix_ShouldNotPassRolledBackOffset_WhenItIsResolved()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11, 12);
        ResolveAll(tracker, 10, 11, 12);

        tracker.TrackRollback(12);
        tracker.TrackRollback(11);
        tracker.TrackRollback(12);

        tracker.Prefix.Value.ShouldBe(11);
        tracker.RestartOffset.ShouldBe(new Offset(11));
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(-1001L)]
    public void TrackRollback_ShouldIgnoreSpecialOffset(long specialOffset)
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10);
        tracker.Resolve(10);

        tracker.TrackRollback(specialOffset);

        tracker.Prefix.Value.ShouldBe(11);
        tracker.RestartOffset.ShouldBeNull();
    }

    [Fact]
    public void Resolve_ShouldIgnoreUnknownOffset()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10);

        tracker.Resolve(42);

        tracker.Prefix.Value.ShouldBe(10);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(-1001L)]
    public void Track_ShouldReplaceSpecialStartOffset(long startOffset)
    {
        ResolvedPrefixTracker tracker = CreateTracker(startOffset, 10);

        tracker.StartOffset.Value.ShouldBe(10);
        tracker.IsPolled.ShouldBeTrue();

        tracker.Track(11);

        tracker.StartOffset.Value.ShouldBe(10);
    }

    [Fact]
    public void Track_ShouldKeepActualStartOffset()
    {
        ResolvedPrefixTracker tracker = CreateTracker(5, 10);

        tracker.StartOffset.Value.ShouldBe(5);
    }

    [Fact]
    public void ExpectedOffset_ShouldReturnOffsetAfterLastTrackedOne()
    {
        ResolvedPrefixTracker tracker = CreateTracker(5, 10, 12);

        tracker.ExpectedOffset.ShouldBe(new Offset(13));
    }

    [Theory]
    [InlineData(5L, 5L)]
    [InlineData(-1L, null)]
    [InlineData(-1001L, null)]
    public void ExpectedOffset_ShouldReturnActualStartOffset_WhenNothingIsPolled(long startOffset, long? expectedOffset)
    {
        ResolvedPrefixTracker tracker = new(startOffset);

        (tracker.ExpectedOffset?.Value).ShouldBe(expectedOffset);
    }

    [Theory]
    [InlineData(5L, 5L)]
    [InlineData(-1L, null)]
    [InlineData(-1001L, null)]
    public void RestartOffset_ShouldReturnActualStartOffset_WhenNothingIsPolledAfterSeek(long startOffset, long? expectedOffset)
    {
        ResolvedPrefixTracker tracker = new(startOffset, true);

        (tracker.RestartOffset?.Value).ShouldBe(expectedOffset);
    }

    // The client might not know the partition yet
    [Fact]
    public void RestartOffset_ShouldReturnNull_WhenNothingIsPolledAfterAssignment()
    {
        ResolvedPrefixTracker tracker = new(5);

        tracker.RestartOffset.ShouldBeNull();
    }

    [Fact]
    public void RestartOffset_ShouldReturnFirstUnresolvedOffset()
    {
        ResolvedPrefixTracker tracker = CreateTracker(5, 10, 11, 12);
        ResolveAll(tracker, 10, 12);

        tracker.RestartOffset.ShouldBe(new Offset(11));

        tracker.Resolve(11);

        tracker.RestartOffset.ShouldBeNull();
    }

    [Fact]
    public void GetPrefixIfResolved_ShouldReturnFirstOtherUnresolvedOffset()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11, 12, 13);
        tracker.Resolve(11);

        tracker.GetPrefixIfResolved([10L, 13L]).Value.ShouldBe(12);
        tracker.GetPrefixIfResolved([12L]).Value.ShouldBe(10);
        tracker.GetPrefixIfResolved([10L, 12L, 13L]).Value.ShouldBe(14);

        // Nothing is actually resolved
        tracker.Prefix.Value.ShouldBe(10);
    }

    [Fact]
    public void GetPrefixIfResolved_ShouldNotPassRolledBackOffset()
    {
        ResolvedPrefixTracker tracker = CreateTracker(5, 10, 11, 12);
        tracker.TrackRollback(11);

        tracker.GetPrefixIfResolved([10L, 11L, 12L]).Value.ShouldBe(11);
    }

    [Fact]
    public void GetPrefixIfResolved_ShouldReturnStartOffset_WhenNothingIsPolled()
    {
        ResolvedPrefixTracker tracker = new(5);

        tracker.GetPrefixIfResolved([]).Value.ShouldBe(5);
    }

    [Fact]
    public void GetUnresolvedUntil_ShouldReturnNull_UntilRecordsBeforeEndArePolled()
    {
        ResolvedPrefixTracker tracker = CreateTracker(0, 0, 1);

        tracker.GetUnresolvedUntil(2).ShouldBe([0, 1]);
        tracker.GetUnresolvedUntil(3).ShouldBeNull();

        tracker.TrackEnd();

        tracker.GetUnresolvedUntil(3).ShouldBe([0, 1]);
    }

    [Fact]
    public void GetUnresolvedUntil_ShouldReturnUnresolvedOffsetsBeforeEnd()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11, 12, 13);
        tracker.Resolve(11);

        tracker.GetUnresolvedUntil(13).ShouldBe([10L, 12L]);
    }

    [Fact]
    public void GetUnresolvedUntil_ShouldReturnEmptyCollection_WhenAllAreResolved()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11);
        ResolveAll(tracker, 10, 11);

        tracker.GetUnresolvedUntil(12).ShouldBe([]);
    }

    [Fact]
    public void GetUnresolvedUntil_ShouldReturnNull_WhenRecordsBeforeEndAreNotPolledYet()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10);
        tracker.Resolve(10);

        tracker.GetUnresolvedUntil(12).ShouldBeNull();
    }

    [Fact]
    public void LeaveOut_ShouldPreventRollbackFromHidingUnresolvedRecords()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11, 12);
        tracker.Resolve(10);

        tracker.LeaveOut([11]);
        tracker.TrackRollback(11);

        tracker.IsLeftOut(11).ShouldBeTrue();
        tracker.IsLeftOut(12).ShouldBeFalse();
        tracker.GetUnresolvedUntil(13).ShouldBe([11L, 12L]);
        tracker.Prefix.Value.ShouldBe(11);
        tracker.RestartOffset.ShouldBe(new Offset(11));

        tracker.TrackRollback(12);
        tracker.GetUnresolvedUntil(12).ShouldBe([11L]);
        tracker.GetUnresolvedUntil(13).ShouldBeNull();

        tracker.Resolve(11);
        tracker.Resolve(12);
        tracker.Prefix.Value.ShouldBe(11);
    }

    // E.g. the first message of a sequence that was filtered out: it's rolled back with the other ones, which tell whether the sequence must be
    // consumed again
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LeaveOut_ShouldPreventRollbackOfResolvedRecordFromHidingUnresolvedRecords(bool isOtherRecordWaiting)
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11);
        tracker.Resolve(10);

        tracker.LeaveOut(isOtherRecordWaiting ? [11] : []);
        tracker.TrackRollback(10);

        tracker.GetUnresolvedUntil(12).ShouldBe([11L]);
        tracker.Prefix.Value.ShouldBe(10);
        tracker.RestartOffset.ShouldBe(new Offset(10));

        tracker.TrackRollback(11);
        (tracker.GetUnresolvedUntil(12) == null).ShouldBe(!isOtherRecordWaiting);
    }

    [Fact]
    public void LeaveOut_ShouldNotIgnorePreviousRollback()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10);
        tracker.TrackRollback(10);

        tracker.LeaveOut([10]);

        tracker.GetUnresolvedUntil(11).ShouldBeNull();
    }

    // The offsets right before the end can be the ones of control, compacted or deleted records
    [Fact]
    public void GetUnresolvedUntil_ShouldReturnUnresolvedOffsets_WhenEndIsPolledAfterOffsetGap()
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10);

        tracker.TrackEnd();

        tracker.GetUnresolvedUntil(12).ShouldBe([10L]);
    }

    [Theory]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(11, false)]
    [InlineData(-1, true)] // End
    [InlineData(-2, false)] // Beginning
    [InlineData(-1001, false)] // Unset
    [InlineData(-2002, false)] // Tail(2)
    public void GetUnresolvedUntil_ShouldReturnEmptyCollectionOnlyFromEnd_WhenNothingIsPolled(long startOffset, bool isAtEnd)
    {
        ResolvedPrefixTracker tracker = new(startOffset);

        (tracker.GetUnresolvedUntil(12)?.Count == 0).ShouldBe(isAtEnd);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, true)]
    [InlineData(12, false)]
    public void GetUnresolvedUntil_ShouldReturnNull_WhenRecordBeforeEndIsRolledBack(long rolledBackOffset, bool isRolledBack)
    {
        ResolvedPrefixTracker tracker = CreateTracker(10, 10, 11, 12);
        ResolveAll(tracker, 10, 11, 12);

        tracker.TrackRollback(rolledBackOffset);

        (tracker.GetUnresolvedUntil(12) == null).ShouldBe(isRolledBack);
    }

    // The consume loop tracks the records while the processing resolves the previous ones
    [Fact]
    public async Task TrackAndResolve_ShouldKeepUnresolvedOffsets_WhenCalledConcurrently()
    {
        const int count = 50_000;
        ResolvedPrefixTracker tracker = new(0);
        TrackRange(0);

        await Task.WhenAll(Task.Run(() => TrackRange(count)), Task.Run(() => ResolveRange(0))).WaitAsync(TimeSpan.FromSeconds(30));

        tracker.Prefix.Value.ShouldBe(count);

        ResolveRange(count);

        tracker.Prefix.Value.ShouldBe(count * 2);

        void TrackRange(int start)
        {
            foreach (int offset in Enumerable.Range(start, count))
            {
                tracker.Track(offset);
            }
        }

        void ResolveRange(int start) => ResolveAll(tracker, [.. Enumerable.Range(start, count).Select(offset => (long)offset)]);
    }

    private static ResolvedPrefixTracker CreateTracker(long startOffset, params long[] polledOffsets)
    {
        ResolvedPrefixTracker tracker = new(startOffset);

        foreach (long offset in polledOffsets)
        {
            tracker.Track(offset);
        }

        return tracker;
    }

    private static void ResolveAll(ResolvedPrefixTracker tracker, params long[] offsets)
    {
        foreach (long offset in offsets)
        {
            tracker.Resolve(offset);
        }
    }
}
