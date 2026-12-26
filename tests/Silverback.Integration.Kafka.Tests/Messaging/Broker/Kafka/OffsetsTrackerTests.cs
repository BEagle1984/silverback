// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class OffsetsTrackerTests
{
    [Fact]
    public void TrackOffset_ShouldAddOffsetFromTopicPartitionOffset()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 2));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 3));

        tracker.GetRollbackOffSets().ShouldBe([new KafkaOffset("topic", 1, 2)]);
        tracker.GetCommitOffsets().ShouldBe([new KafkaOffset("topic", 1, 3)]);
    }

    [Fact]
    public void TrackOffset_ShouldKeepLatestCommitOffsetPerPartition()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 2));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 3));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 2, 4));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 2, 5));

        tracker.GetCommitOffsets().ShouldBe(
            [
                new KafkaOffset("topic", 1, 3),
                new KafkaOffset("topic", 2, 5)
            ],
            true);
    }

    [Fact]
    public void TrackOffset_ShouldKeepFirstRollbackOffsetPerPartition()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 2));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 3));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 2, 4));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 2, 5));

        tracker.GetRollbackOffSets().ShouldBe(
            [
                new KafkaOffset("topic", 1, 2),
                new KafkaOffset("topic", 2, 4)
            ],
            true);
    }

    [Fact]
    public void GetRollbackOffset_ShouldReturnFirstTrackedOffsetOfPartition()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 2));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 3));
        tracker.TrackOffset(new TopicPartitionOffset("topic", 2, 4));

        tracker.GetRollbackOffset(new TopicPartition("topic", 1)).ShouldBe(new KafkaOffset("topic", 1, 2));
        tracker.GetRollbackOffset(new TopicPartition("topic", 2)).ShouldBe(new KafkaOffset("topic", 2, 4));
    }

    [Fact]
    public void GetRollbackOffset_ShouldReturnNull_WhenPartitionIsNotTracked()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new TopicPartitionOffset("topic", 1, 2));

        tracker.GetRollbackOffset(new TopicPartition("topic", 3)).ShouldBeNull();
    }

    [Fact]
    public void UntrackPartition_ShouldRemovePartitionOffsets()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new KafkaOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 3));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 4));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 5));

        tracker.UntrackPartition(new TopicPartition("topic", 1));

        tracker.GetRollbackOffSets().ShouldBe([new KafkaOffset("topic", 2, 4)]);
        tracker.GetCommitOffsets().ShouldBe([new KafkaOffset("topic", 2, 5)]);
    }

    [Fact]
    public void CommitOffset_ShouldUpdateRollbackOffset()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new KafkaOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 3));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 4));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 5));

        tracker.Commit(new KafkaOffset("topic", 1, 2));

        tracker.GetRollbackOffSets().ShouldBe(
            [
                new KafkaOffset("topic", 1, 3),
                new KafkaOffset("topic", 2, 4)
            ],
            true);
        tracker.GetCommitOffsets().ShouldBe(
            [
                new KafkaOffset("topic", 1, 3),
                new KafkaOffset("topic", 2, 5)
            ],
            true);
    }

    [Fact]
    public void GetCommitOffsets_ShouldReturnLatestOffsetPerPartition()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new KafkaOffset("topic", 1, 1));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 3));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 4));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 5));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 6));

        tracker.GetCommitOffsets().ShouldBe(
            [
                new KafkaOffset("topic", 1, 3),
                new KafkaOffset("topic", 2, 6)
            ],
            true);
    }

    [Fact]
    public void GetRollbackOffsets_ShouldReturnFirstOffsetPerPartition()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new KafkaOffset("topic", 1, 1));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 3));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 4));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 5));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 6));

        tracker.GetRollbackOffSets().ShouldBe(
            [
                new KafkaOffset("topic", 1, 1),
                new KafkaOffset("topic", 2, 4)
            ],
            true);
    }

    [Fact]
    public void TrackAssignedOffset_ShouldTrackPositionWithoutPolledRecords()
    {
        OffsetsTracker tracker = new();

        tracker.TrackAssignedOffset(new TopicPartitionOffset("topic", 1, 2));

        tracker.GetRollbackOffSets().ShouldBe([new KafkaOffset("topic", 1, 2)]);
        tracker.GetCommitOffsets().ShouldBe([new KafkaOffset("topic", 1, Offset.Unset)]);
    }

    [Fact]
    public void TrackAssignedOffset_ShouldReplaceTrackedOffsets()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new KafkaOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 3));

        tracker.TrackAssignedOffset(new TopicPartitionOffset("topic", 1, 7));

        tracker.GetRollbackOffSets().ShouldBe([new KafkaOffset("topic", 1, 7)]);
        tracker.GetCommitOffsets().ShouldBe([new KafkaOffset("topic", 1, Offset.Unset)]);
    }

    [Theory]
    [InlineData(-1, -1)] // End
    [InlineData(-2, -1001)] // Beginning
    [InlineData(-1000, -1001)] // Stored
    [InlineData(-1001, -1001)] // Unset
    [InlineData(-2005, -1001)] // The fifth last one
    public void TrackAssignedOffset_ShouldTrackUnknownPosition_WhenOffsetMustBeLookedUp(long offset, long trackedOffset)
    {
        OffsetsTracker tracker = new();
        TopicPartition topicPartition = new("topic", 1);

        tracker.TrackAssignedOffset(new TopicPartitionOffset(topicPartition, offset));

        tracker.GetRollbackOffset(topicPartition).ShouldBe(new KafkaOffset(topicPartition, trackedOffset));

        // Not the assigned offset, or the partition would be sought to it again
        tracker.TrackOffset(new TopicPartitionOffset(topicPartition, 10));
        tracker.TrackOffset(new TopicPartitionOffset(topicPartition, 11));

        tracker.GetReplayOffset(topicPartition).ShouldBe(new KafkaOffset(topicPartition, 10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)] // Beginning
    public void IsPolled_ShouldReturnTrue_WhenRecordIsPolledSinceAssignment(long offset)
    {
        OffsetsTracker tracker = new();
        TopicPartition topicPartition = new("topic", 1);

        tracker.IsPolled(topicPartition).ShouldBeFalse();

        tracker.TrackAssignedOffset(new TopicPartitionOffset(topicPartition, offset));

        tracker.IsPolled(topicPartition).ShouldBeFalse();

        tracker.TrackOffset(new TopicPartitionOffset(topicPartition, 0));

        tracker.IsPolled(topicPartition).ShouldBeTrue();

        tracker.TrackAssignedOffset(new TopicPartitionOffset(topicPartition, offset));

        tracker.IsPolled(topicPartition).ShouldBeFalse();
    }

    [Fact]
    public void GetNotPolledOffset_ShouldReturnAssignedOffset_WhenNoRecordIsPolled()
    {
        OffsetsTracker tracker = new();

        tracker.TrackAssignedOffset(new TopicPartitionOffset("topic", 1, 2));

        tracker.GetNotPolledOffset(new TopicPartition("topic", 1)).ShouldBe(new KafkaOffset("topic", 1, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetNotPolledOffset_ShouldReturnNull_WhenRecordIsPolled(bool isCommitted)
    {
        OffsetsTracker tracker = new();

        tracker.TrackAssignedOffset(new TopicPartitionOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 1, 2));

        if (isCommitted)
            tracker.Commit(new KafkaOffset("topic", 1, 2));

        tracker.GetNotPolledOffset(new TopicPartition("topic", 1)).ShouldBeNull();
    }

    [Fact]
    public void GetNotPolledOffset_ShouldReturnNull_WhenSpecialOffsetIsAssignedOrPartitionIsNotTracked()
    {
        OffsetsTracker tracker = new();

        tracker.TrackAssignedOffset(new TopicPartitionOffset("topic", 1, Offset.End));

        tracker.GetNotPolledOffset(new TopicPartition("topic", 1)).ShouldBeNull();
        tracker.GetNotPolledOffset(new TopicPartition("topic", 2)).ShouldBeNull();
    }

    [Fact]
    public void GetReplayOffset_ShouldReturnFirstUncommittedOffset()
    {
        OffsetsTracker tracker = new();

        for (int offset = 0; offset < 5; offset++)
        {
            tracker.TrackOffset(new KafkaOffset("topic", 1, offset));
        }

        tracker.TrackOffset(new KafkaOffset("topic", 2, 7));
        tracker.Commit(new KafkaOffset("topic", 1, 0));
        tracker.Commit(new KafkaOffset("topic", 1, 1));

        tracker.GetReplayOffset(new TopicPartition("topic", 1)).ShouldBe(new KafkaOffset("topic", 1, 2));
        tracker.GetReplayOffset(new TopicPartition("topic", 2)).ShouldBe(new KafkaOffset("topic", 2, 7));
    }

    [Fact]
    public void GetReplayOffset_ShouldReturnNull_WhenAllTrackedOffsetsAreCommitted()
    {
        OffsetsTracker tracker = new();

        for (int offset = 0; offset < 5; offset++)
        {
            tracker.TrackOffset(new KafkaOffset("topic", 1, offset));
            tracker.Commit(new KafkaOffset("topic", 1, offset));
        }

        tracker.GetReplayOffset(new TopicPartition("topic", 1)).ShouldBeNull();
    }

    [Fact]
    public void GetReplayOffset_ShouldReturnNull_WhenNoRecordIsPolled()
    {
        OffsetsTracker tracker = new();

        tracker.TrackAssignedOffset(new TopicPartitionOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 2, Offset.End));

        tracker.GetReplayOffset(new TopicPartition("topic", 1)).ShouldBeNull();
        tracker.GetReplayOffset(new TopicPartition("topic", 2)).ShouldBeNull();
        tracker.GetReplayOffset(new TopicPartition("topic", 3)).ShouldBeNull();
    }

    [Fact]
    public void Clear_ShouldRemoveAllOffsets()
    {
        OffsetsTracker tracker = new();

        tracker.TrackOffset(new KafkaOffset("topic", 1, 2));
        tracker.TrackOffset(new KafkaOffset("topic", 2, 4));
        tracker.TrackAssignedOffset(new TopicPartitionOffset("topic", 3, 6));

        tracker.Clear();

        tracker.GetRollbackOffSets().ShouldBeEmpty();
        tracker.GetCommitOffsets().ShouldBeEmpty();
        tracker.GetReplayOffset(new TopicPartition("topic", 1)).ShouldBeNull();
        tracker.GetNotPolledOffset(new TopicPartition("topic", 3)).ShouldBeNull();
    }

    [Fact]
    public void GetCommitIdentifiers_ShouldReturnLastOffsetPerPartition()
    {
        IBrokerMessageIdentifiersTracker tracker = new OffsetsTracker();

        tracker.TrackIdentifier(new KafkaOffset("topic", 1, 1));
        tracker.TrackIdentifier(new KafkaOffset("topic", 1, 2));
        tracker.TrackIdentifier(new KafkaOffset("topic", 1, 3));
        tracker.TrackIdentifier(new KafkaOffset("topic", 2, 4));
        tracker.TrackIdentifier(new KafkaOffset("topic", 2, 5));
        tracker.TrackIdentifier(new KafkaOffset("topic", 2, 6));

        tracker.GetCommitIdentifiers().ShouldBe(
            [
                new KafkaOffset("topic", 1, 3),
                new KafkaOffset("topic", 2, 6)
            ],
            true);
    }

    [Fact]
    public void TrackIdentifier_ShouldTrackLastChunkForCommitAndFirstOneForRollback_WhenMessageIsChunked()
    {
        IBrokerMessageIdentifiersTracker offsets = new OffsetsTracker();

        offsets.TrackIdentifier(new KafkaOffset("topic1", 3, 42) { LastChunkOffset = 45 });

        offsets.GetCommitIdentifiers().ShouldBe([new KafkaOffset("topic1", 3, 45)]);
        offsets.GetRollbackIdentifiers().ShouldBe([new KafkaOffset("topic1", 3, 42)]);
    }

    [Fact]
    public void GetRollbackIdentifiers_ShouldReturnFirstOffsetPerPartition()
    {
        IBrokerMessageIdentifiersTracker tracker = new OffsetsTracker();

        tracker.TrackIdentifier(new KafkaOffset("topic", 1, 1));
        tracker.TrackIdentifier(new KafkaOffset("topic", 1, 2));
        tracker.TrackIdentifier(new KafkaOffset("topic", 1, 3));
        tracker.TrackIdentifier(new KafkaOffset("topic", 2, 4));
        tracker.TrackIdentifier(new KafkaOffset("topic", 2, 5));
        tracker.TrackIdentifier(new KafkaOffset("topic", 2, 6));

        tracker.GetRollbackIdentifiers().ShouldBe(
            [
                new KafkaOffset("topic", 1, 1),
                new KafkaOffset("topic", 2, 4)
            ],
            true);
    }
}
