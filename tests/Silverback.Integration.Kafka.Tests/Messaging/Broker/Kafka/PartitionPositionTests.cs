// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionPositionTests
{
    [Fact]
    public void None_ShouldReturnNewUnknownPosition()
    {
        PartitionPosition position = PartitionPosition.None();

        position.IsUnknown.ShouldBeTrue();
        position.Tracker.ShouldBeNull();
        position.SoughtOffset.ShouldBeNull();
        position.Replacement.ShouldBeNull();
        PartitionPosition.None().ShouldNotBeSameAs(position);
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(-1, true)] // Offset.End
    [InlineData(-2, true)] // Offset.Beginning
    [InlineData(-1001, true)] // Offset.Unset
    [InlineData(-2003, true)] // Offset.Tail
    public void Assigned_ShouldReturnPositionOfAssignedOffset(long assignedOffset, bool isUnknown)
    {
        PartitionPosition position = PartitionPosition.Assigned(assignedOffset);

        position.IsUnknown.ShouldBe(isUnknown);
        position.Tracker.ShouldNotBeNull().IsPolled.ShouldBeFalse();
        position.Tracker.RestartOffset.ShouldBeNull();
        position.SoughtOffset.ShouldBeNull();
        position.Replacement.ShouldBeNull();
    }

    // The client resets a start offset that doesn't exist (anymore)
    [Theory]
    [InlineData(10, 9, true)]
    [InlineData(10, 10, false)]
    [InlineData(10, 100, false)]
    [InlineData(-1, 0, false)]
    [InlineData(-2, 0, false)]
    [InlineData(-1001, 0, false)]
    public void AssignedStatically_ShouldReturnPositionSetByFirstRecord(long startOffset, long firstOffset, bool isReplacing)
    {
        PartitionPosition position = PartitionPosition.AssignedStatically(startOffset);
        position.Tracker.ShouldBeNull();
        position.IsUnknown.ShouldBeTrue();

        position.Track(firstOffset);

        position.Tracker.ShouldNotBeNull().StartOffset.Value.ShouldBe(firstOffset);
        position.Tracker.RestartOffset.ShouldBe(new Offset(firstOffset));
        (position.Replacement != null).ShouldBe(isReplacing);
    }

    [Fact]
    public void Moved_ShouldReturnPositionToBeConsumedAgain()
    {
        PartitionPosition position = PartitionPosition.Moved(5);

        position.IsUnknown.ShouldBeFalse();
        position.Tracker.ShouldNotBeNull().RestartOffset.ShouldBe(new Offset(5));
        position.SoughtOffset.ShouldBeNull();
        position.Replacement.ShouldNotBeNull();
        position.MustStorePrefix(6, 5).ShouldBeTrue();
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(-1, true)]
    [InlineData(-2, true)]
    [InlineData(-2003, true)]
    public void IsUnknown_ShouldDependOnSoughtOffset(long soughtOffset, bool isUnknown)
    {
        PartitionPosition position = Poll(10);

        position.Seek(soughtOffset);

        position.IsUnknown.ShouldBe(isUnknown);
        position.SoughtOffset.ShouldBe(new Offset(soughtOffset));
        position.Tracker.ShouldNotBeNull().Prefix.Value.ShouldBe(10);
        position.Replacement.ShouldBeNull();

        position.ForgetSoughtOffset();

        position.IsUnknown.ShouldBeFalse();
        position.SoughtOffset.ShouldBeNull();
    }

    [Fact]
    public void GetOrAddTracker_ShouldCreateTrackerOnlyOnce()
    {
        PartitionPosition position = PartitionPosition.None();

        ResolvedPrefixTracker tracker = position.GetOrAddTracker();

        tracker.StartOffset.ShouldBe(Offset.Unset);
        position.GetOrAddTracker().ShouldBeSameAs(tracker);
        position.Tracker.ShouldBeSameAs(tracker);
    }

    [Fact]
    public void Track_ShouldNotReplaceAgain_WhenNextRecordPrecedesStaticStartOffsetToo()
    {
        PartitionPosition position = PartitionPosition.AssignedStatically(10);
        position.Track(3);
        position.Replacement.ShouldNotBeNull().Complete();

        position.Track(4);

        position.Replacement.ShouldBeNull();
    }

    [Fact]
    public void TrackEnd_ShouldKeepPosition_WhenPositionIsKnown()
    {
        PartitionPosition position = Poll(10);

        position.TrackEnd();

        position.Tracker.ShouldNotBeNull().Prefix.Value.ShouldBe(10);
        position.Tracker.GetUnresolvedUntil(100).ShouldBe([10]);
    }

    [Fact]
    public void TrackEnd_ShouldSetPosition_WhenPartitionIsNotSought()
    {
        PartitionPosition position = PartitionPosition.Assigned(Offset.Unset);

        position.TrackEnd();

        position.Tracker.ShouldNotBeNull().Prefix.ShouldBe(Offset.End);
        position.IsUnknown.ShouldBeTrue();
        position.SoughtOffset.ShouldBeNull();
    }

    [Fact]
    public void TrackEnd_ShouldSetSoughtOffset_WhenPartitionIsSought()
    {
        PartitionPosition position = Poll(10);
        position.Seek(Offset.Beginning);

        position.TrackEnd();

        position.SoughtOffset.ShouldBe(Offset.End);
        position.Tracker.ShouldNotBeNull().Prefix.Value.ShouldBe(10);
    }

    [Fact]
    public void Restart_ShouldReplaceTrackerAndKeepStoredPrefix()
    {
        PartitionPosition position = Poll(10, 11, 12);
        ResolvedPrefixTracker previousTracker = position.Tracker.ShouldNotBeNull();
        position.SetStoredPrefix(12);

        position.Restart(10);
        previousTracker.Resolve(10);

        position.Tracker.RestartOffset.ShouldBe(new Offset(10));
        position.Tracker.Prefix.Value.ShouldBe(10);
        position.MustStorePrefix(11, 10).ShouldBeFalse();
        position.MustStorePrefix(13, 10).ShouldBeTrue();
    }

    [Fact]
    public void Replacement_ShouldBeNewOne_WhenRestartedAgain()
    {
        PartitionPosition position = PartitionPosition.Assigned(10);
        position.Restart(10);
        OffsetReplacement previousReplacement = position.Replacement.ShouldNotBeNull();
        position.Restart(10);
        previousReplacement.Complete();

        OffsetReplacement replacement = position.Replacement.ShouldNotBeNull();
        replacement.Complete();

        position.Replacement.ShouldBeNull();
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public void MustStorePrefix_ShouldReturnTrue_WhenPrefixIsPastStartOffsetAndStoredPrefix(long prefix, bool expected)
    {
        PartitionPosition position = PartitionPosition.None();

        position.MustStorePrefix(prefix, 5).ShouldBe(prefix > 5);

        position.SetStoredPrefix(7);

        position.MustStorePrefix(prefix, 5).ShouldBe(expected);
    }

    [Fact]
    public void IsStored_ShouldReturnWhetherOffsetPrecedesStoredPrefix()
    {
        PartitionPosition position = Poll(10, 11, 12);

        position.IsStored(10).ShouldBeFalse();

        position.SetStoredPrefix(12);

        position.IsStored(11).ShouldBeTrue();
        position.IsStored(12).ShouldBeFalse();
    }

    [Fact]
    public void TakeStoredCount_ShouldCountOffsetsOnceStoredPrefixIncludesThem()
    {
        PartitionPosition position = Poll(10, 11, 12, 13);
        position.AddCompleted(13);
        position.AddCompleted(11);
        position.AddCompleted(12);

        position.TakeStoredCount().ShouldBe(0);

        position.SetStoredPrefix(13);

        position.TakeStoredCount().ShouldBe(2);
        position.TakeStoredCount().ShouldBe(0);

        position.SetStoredPrefix(14);

        position.TakeStoredCount().ShouldBe(1);
    }

    [Fact]
    public void TakeStoredCount_ShouldIgnoreOffsetsOfPreviousPosition_WhenRestarted()
    {
        PartitionPosition position = Poll(10, 11);
        position.AddCompleted(11);

        position.Restart(10);
        position.SetStoredPrefix(12);

        position.TakeStoredCount().ShouldBe(0);
    }

    private static PartitionPosition Poll(params long[] offsets)
    {
        PartitionPosition position = PartitionPosition.Assigned(offsets[0]);

        foreach (long offset in offsets)
        {
            position.Track(offset);
        }

        return position;
    }
}
