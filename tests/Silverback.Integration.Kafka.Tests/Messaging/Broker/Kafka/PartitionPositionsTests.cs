// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionPositionsTests
{
    private static readonly TopicPartition Partition0 = new("topic", 0);

    private static readonly TopicPartition Partition1 = new("topic", 1);

    private readonly PartitionPositions _positions = new();

    [Theory]
    [InlineData(5L, 5L)]
    [InlineData(-1L, -1L)] // Offset.End
    [InlineData(-2L, null)] // Offset.Beginning
    [InlineData(-1001L, null)] // Offset.Unset
    public void GetPosition_ShouldReturnAssignedOffset(long assignedOffset, long? expectedPosition)
    {
        _positions.Assign(new TopicPartitionOffset(Partition0, assignedOffset));

        GetPosition().ShouldBe(expectedPosition);
        _positions.GetPosition(Partition1).ShouldBeNull();
    }

    [Theory]
    [InlineData(5L, 5L)]
    [InlineData(-1L, -1L)]
    [InlineData(-2L, null)]
    [InlineData(-2003L, null)] // Offset.Tail
    public void GetPosition_ShouldReturnSoughtOffset(long soughtOffset, long? expectedPosition)
    {
        Poll(10);

        _positions.Seek(new TopicPartitionOffset(Partition0, soughtOffset));

        GetPosition().ShouldBe(expectedPosition);
        _positions.GetSoughtOffset(Partition0).ShouldBe(new Offset(soughtOffset));
    }

    [Fact]
    public void GetPosition_ShouldReturnPrefix()
    {
        Poll(10, 11);

        GetPosition().ShouldBe(10);

        _positions.GetTracker(Partition0)!.Resolve(10);

        GetPosition().ShouldBe(11);
    }

    [Fact]
    public void ForgetSoughtOffset_ShouldRestorePrefix()
    {
        Poll(10);
        _positions.Seek(new TopicPartitionOffset(Partition0, 5));

        _positions.ForgetSoughtOffset(Partition0);

        _positions.GetSoughtOffset(Partition0).ShouldBeNull();
        GetPosition().ShouldBe(10);
    }

    [Fact]
    public void StartFromSoughtOffset_ShouldReplaceTrackerAndForgetStoredPrefix()
    {
        Poll(10);
        ResolvedPrefixTracker previousTracker = _positions.GetTracker(Partition0)!;
        _positions.SetStoredPrefix(Partition0, 11);
        _positions.Seek(new TopicPartitionOffset(Partition0, 5));

        _positions.StartFromSoughtOffset(Partition0);

        _positions.GetTracker(Partition0).ShouldNotBe(previousTracker);
        _positions.GetTracker(Partition0)!.RestartOffset.ShouldBe(new Offset(5));
        _positions.GetSoughtOffset(Partition0).ShouldBeNull();
        _positions.MustStorePrefix(Partition0, 6, 5).ShouldBeTrue();
    }

    [Fact]
    public void IsStored_ShouldReturnWhetherOffsetPrecedesStoredPrefix()
    {
        Poll(10, 11, 12);

        _positions.IsStored(new KafkaOffset(Partition0, 10)).ShouldBeFalse();

        _positions.SetStoredPrefix(Partition0, 12);

        _positions.IsStored(new KafkaOffset(Partition0, 11)).ShouldBeTrue();
        _positions.IsStored(new KafkaOffset(Partition0, 12)).ShouldBeFalse();
    }

    [Fact]
    public void TakeStoredCount_ShouldCountOffsetsOnceStoredPrefixIncludesThem()
    {
        Poll(10, 11, 12, 13);
        _positions.AddCompleted(new KafkaOffset(Partition0, 13));
        _positions.AddCompleted(new KafkaOffset(Partition0, 11));
        _positions.AddCompleted(new KafkaOffset(Partition0, 12));

        _positions.TakeStoredCount(Partition0).ShouldBe(0);

        _positions.SetStoredPrefix(Partition0, 13);

        _positions.TakeStoredCount(Partition0).ShouldBe(2);
        _positions.TakeStoredCount(Partition0).ShouldBe(0);

        _positions.SetStoredPrefix(Partition0, 14);

        _positions.TakeStoredCount(Partition0).ShouldBe(1);
    }

    [Fact]
    public void TakeStoredCount_ShouldReturnZero_WhenNothingWasCompleted() => _positions.TakeStoredCount(Partition0).ShouldBe(0);

    [Theory]
    [InlineData("restart")]
    [InlineData("seek")]
    [InlineData("assign")]
    [InlineData("clear")]
    public void TakeStoredCount_ShouldIgnoreOffsetsOfPreviousPosition(string change)
    {
        Poll(10, 11);
        _positions.AddCompleted(new KafkaOffset(Partition0, 11));

        switch (change)
        {
            case "restart":
                _positions.Restart(new TopicPartitionOffset(Partition0, 10));
                break;
            case "seek":
                _positions.Seek(new TopicPartitionOffset(Partition0, 10));
                _positions.StartFromSoughtOffset(Partition0);
                break;
            case "assign":
                _positions.Assign(new TopicPartitionOffset(Partition0, 10));
                break;
            default:
                _positions.Clear();
                break;
        }

        _positions.SetStoredPrefix(Partition0, 12);

        _positions.TakeStoredCount(Partition0).ShouldBe(0);
    }

    [Fact]
    public void Restart_ShouldReplaceTrackerAndKeepStoredPrefix()
    {
        Poll(10, 11, 12);
        ResolvedPrefixTracker previousTracker = _positions.GetTracker(Partition0)!;
        _positions.SetStoredPrefix(Partition0, 12);

        _positions.Restart(new TopicPartitionOffset(Partition0, 10));
        previousTracker.Resolve(10);

        _positions.GetTracker(Partition0)!.RestartOffset.ShouldBe(new Offset(10));
        GetPosition().ShouldBe(10);
        _positions.MustStorePrefix(Partition0, 11, 10).ShouldBeFalse();
        _positions.MustStorePrefix(Partition0, 13, 10).ShouldBeTrue();
    }

    [Fact]
    public void Assign_ShouldForgetPreviousPosition()
    {
        Poll(10);
        _positions.SetStoredPrefix(Partition0, 11);
        _positions.Seek(new TopicPartitionOffset(Partition0, 20));

        _positions.Assign(new TopicPartitionOffset(Partition0, 3));

        GetPosition().ShouldBe(3);
        _positions.GetSoughtOffset(Partition0).ShouldBeNull();
        _positions.GetTracker(Partition0)!.IsPolled.ShouldBeFalse();
        _positions.GetTracker(Partition0)!.RestartOffset.ShouldBeNull();
        _positions.MustStorePrefix(Partition0, 4, 3).ShouldBeTrue();
    }

    [Fact]
    public void SetEnd_ShouldSetPosition_WhenPartitionIsNotSought()
    {
        _positions.SetEnd(Partition0);

        GetPosition().ShouldBe(Offset.End.Value);
        _positions.GetSoughtOffset(Partition0).ShouldBeNull();
    }

    [Fact]
    public void SetEnd_ShouldSetSoughtOffset_WhenPartitionIsSought()
    {
        Poll(10);
        _positions.Seek(new TopicPartitionOffset(Partition0, Offset.Beginning));

        _positions.SetEnd(Partition0);

        _positions.GetSoughtOffset(Partition0).ShouldBe(Offset.End);
        _positions.GetTracker(Partition0)!.Prefix.Value.ShouldBe(10);
    }

    [Fact]
    public void GetOrAddTracker_ShouldCreateTrackerOnlyOnce()
    {
        _positions.GetTracker(Partition0).ShouldBeNull();

        ResolvedPrefixTracker tracker = _positions.GetOrAddTracker(Partition0);

        tracker.StartOffset.ShouldBe(Offset.Unset);
        _positions.GetOrAddTracker(Partition0).ShouldBe(tracker);
        _positions.GetTracker(Partition0).ShouldBe(tracker);
        _positions.GetTracker(Partition1).ShouldBeNull();
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public void MustStorePrefix_ShouldReturnTrue_WhenPrefixIsPastStartOffsetAndStoredPrefix(long prefix, bool expected)
    {
        _positions.MustStorePrefix(Partition0, prefix, 5).ShouldBe(prefix > 5);

        _positions.SetStoredPrefix(Partition0, 7);

        _positions.MustStorePrefix(Partition0, prefix, 5).ShouldBe(expected);
        _positions.MustStorePrefix(Partition1, prefix, 5).ShouldBe(prefix > 5);
    }

    [Fact]
    public void Remove_ShouldForgetPartition()
    {
        Poll(10);
        _positions.Assign(new TopicPartitionOffset(Partition1, 20));
        _positions.SetStoredPrefix(Partition0, 11);
        _positions.Seek(new TopicPartitionOffset(Partition0, 5));

        _positions.Remove(Partition0);

        GetPosition().ShouldBeNull();
        _positions.GetTracker(Partition0).ShouldBeNull();
        _positions.MustStorePrefix(Partition0, 11, 10).ShouldBeTrue();
        _positions.GetPosition(Partition1).ShouldBe(new Offset(20));
    }

    [Fact]
    public void Clear_ShouldForgetEveryPartition()
    {
        Poll(10);
        _positions.Assign(new TopicPartitionOffset(Partition1, 20));
        _positions.SetStoredPrefix(Partition0, 11);
        _positions.Seek(new TopicPartitionOffset(Partition1, 5));

        _positions.Clear();

        GetPosition().ShouldBeNull();
        _positions.GetPosition(Partition1).ShouldBeNull();
        _positions.MustStorePrefix(Partition0, 11, 10).ShouldBeTrue();
    }

    [Fact]
    public void GetReplacement_ShouldReturnNull_WhenPositionDidNotGoBack()
    {
        _positions.GetReplacement(Partition0).ShouldBeNull();

        _positions.Assign(new TopicPartitionOffset(Partition0, 10));
        Poll(10, 11);
        _positions.Seek(new TopicPartitionOffset(Partition0, 5));

        _positions.GetReplacement(Partition0).ShouldBeNull();
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("seek")]
    [InlineData("start over")]
    public void GetReplacement_ShouldReturnNewReplacementUntilCompleted_WhenPositionGoesBack(string change)
    {
        GoBack();
        OffsetReplacement previousReplacement = _positions.GetReplacement(Partition0).ShouldNotBeNull();
        GoBack();
        previousReplacement.Complete();

        OffsetReplacement replacement = _positions.GetReplacement(Partition0).ShouldNotBeNull();
        _positions.GetReplacement(Partition1).ShouldBeNull();

        replacement.Complete();

        _positions.GetReplacement(Partition0).ShouldBeNull();

        void GoBack()
        {
            switch (change)
            {
                case "restart":
                    _positions.Restart(new TopicPartitionOffset(Partition0, 10));
                    break;
                case "seek":
                    _positions.Seek(new TopicPartitionOffset(Partition0, 10));
                    _positions.StartFromSoughtOffset(Partition0);
                    break;
                default:
                    _positions.StartOver(new TopicPartitionOffset(Partition0, 10));
                    break;
            }
        }
    }

    [Theory]
    [InlineData("assign")]
    [InlineData("remove")]
    [InlineData("clear")]
    public void GetReplacement_ShouldReturnNull_WhenPositionIsForgotten(string change)
    {
        _positions.Restart(new TopicPartitionOffset(Partition0, 10));

        switch (change)
        {
            case "assign":
                _positions.Assign(new TopicPartitionOffset(Partition0, 10));
                break;
            case "remove":
                _positions.Remove(Partition0);
                break;
            default:
                _positions.Clear();
                break;
        }

        _positions.GetReplacement(Partition0).ShouldBeNull();
    }

    // The client resets a start offset that doesn't exist (anymore)
    [Theory]
    [InlineData(9, true)]
    [InlineData(10, false)]
    [InlineData(100, false)]
    public void Track_ShouldStartFromFirstRecord_WhenPartitionIsAssignedStatically(long firstOffset, bool isReplacing)
    {
        _positions.AssignStatically(new TopicPartitionOffset(Partition0, 10));
        _positions.GetTracker(Partition0).ShouldBeNull();
        GetPosition().ShouldBeNull();

        _positions.Track(new TopicPartitionOffset(Partition0, firstOffset));

        _positions.GetTracker(Partition0)!.StartOffset.Value.ShouldBe(firstOffset);
        _positions.GetTracker(Partition0)!.RestartOffset!.Value.Value.ShouldBe(firstOffset);
        (_positions.GetReplacement(Partition0) != null).ShouldBe(isReplacing);
    }

    [Fact]
    public void Track_ShouldNotReplaceAgain_WhenNextRecordPrecedesStaticStartOffsetToo()
    {
        _positions.AssignStatically(new TopicPartitionOffset(Partition0, 10));
        _positions.Track(new TopicPartitionOffset(Partition0, 3));
        _positions.GetReplacement(Partition0)!.Complete();

        _positions.Track(new TopicPartitionOffset(Partition0, 4));

        _positions.GetReplacement(Partition0).ShouldBeNull();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-1001)]
    public void Track_ShouldNotReplace_WhenStaticStartOffsetIsSpecial(long startOffset)
    {
        _positions.AssignStatically(new TopicPartitionOffset(Partition0, startOffset));

        _positions.Track(new TopicPartitionOffset(Partition0, 0));

        _positions.GetReplacement(Partition0).ShouldBeNull();
    }

    [Theory]
    [InlineData("assign")]
    [InlineData("remove")]
    [InlineData("clear")]
    public void Track_ShouldNotReplace_WhenStaticStartOffsetIsForgotten(string change)
    {
        _positions.AssignStatically(new TopicPartitionOffset(Partition0, 10));

        switch (change)
        {
            case "assign":
                _positions.Assign(new TopicPartitionOffset(Partition0, 3));
                break;
            case "remove":
                _positions.Remove(Partition0);
                break;
            default:
                _positions.Clear();
                break;
        }

        _positions.Track(new TopicPartitionOffset(Partition0, 3));

        _positions.GetReplacement(Partition0).ShouldBeNull();
    }

    private long? GetPosition() => _positions.GetPosition(Partition0)?.Value;

    private void Poll(params long[] offsets)
    {
        foreach (long offset in offsets)
        {
            _positions.Track(new TopicPartitionOffset(Partition0, offset));
        }
    }
}
