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
