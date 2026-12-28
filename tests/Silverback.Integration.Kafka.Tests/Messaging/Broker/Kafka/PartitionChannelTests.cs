// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionChannelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void InstanceId_ShouldDistinguishChannelsOfSamePartition()
    {
        using PartitionChannel first = CreateChannel();
        using PartitionChannel second = CreateChannel();

        first.InstanceId.ShouldNotBe(Guid.Empty);
        second.InstanceId.ShouldNotBe(first.InstanceId);
        second.Id.ShouldBe(first.Id);
    }

    [Fact]
    public void TrackRollback_ShouldKeepLowestOffsetOfEachPartition()
    {
        using PartitionChannel channel = CreateChannel();

        channel.RolledBackOffsets.ShouldBeNull();

        channel.TrackRollback(new KafkaOffset("topic", 0, 5));
        channel.TrackRollback(new KafkaOffset("topic", 1, 7));
        channel.TrackRollback(new KafkaOffset("topic", 0, 3));
        channel.TrackRollback(new KafkaOffset("topic", 0, 4));
        channel.TrackRollback(new KafkaOffset("topic", 1, 8));

        channel.RolledBackOffsets.ShouldBe(
            new Dictionary<TopicPartition, Offset>
            {
                [new TopicPartition("topic", 0)] = 3,
                [new TopicPartition("topic", 1)] = 7
            },
            true);
    }

    [Theory]
    [InlineData(-1L)] // Offset.End
    [InlineData(-2L)] // Offset.Beginning
    [InlineData(-1001L)] // Offset.Unset
    public void TrackRollback_ShouldTrackRollbackWithoutOffset_WhenOffsetIsSpecial(long specialOffset)
    {
        using PartitionChannel channel = CreateChannel();

        channel.TrackRollback(new KafkaOffset("topic", 0, specialOffset));

        channel.RolledBackOffsets.ShouldNotBeNull().ShouldBeEmpty();

        channel.TrackRollback(new KafkaOffset("topic", 0, 5));
        channel.TrackRollback(new KafkaOffset("topic", 0, specialOffset));

        channel.RolledBackOffsets.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<TopicPartition, Offset>(new TopicPartition("topic", 0), 5));
    }

    [Fact]
    public void IsEnding_ShouldReturnTrueOnceReadingIsCanceled()
    {
        using PartitionChannel channel = CreateChannel();

        channel.IsEnding.ShouldBeFalse();

        channel.StartReading(new ChannelIncarnation(Substitute.For<IConsumer>(), CancellationToken.None));

        channel.IsEnding.ShouldBeFalse();

        channel.CancelReading();

        channel.IsEnding.ShouldBeTrue();
    }

    [Fact]
    public async Task IsStoppedAndDead_ShouldReturnTrueOnceProcessingIsCompleted_WhenStopIsRequested()
    {
        using PartitionChannel channel = CreateChannel();
        using CancellationTokenSource processingTokenSource = new();

        channel.IsStoppedAndDead.ShouldBeFalse();

        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>(), processingTokenSource.Token);
        channel.StartReading(incarnation);
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        incarnation.RunAsync(() => processing.Task).FireAndForget();

        channel.IsStoppedAndDead.ShouldBeFalse();

        await processingTokenSource.CancelAsync();

        channel.IsStoppedAndDead.ShouldBeFalse();

        processing.TrySetResult();
        await incarnation.Dead.WaitAsync(Timeout);

        channel.IsStoppedAndDead.ShouldBeTrue();
    }

    [Fact]
    public async Task IsStoppedAndDead_ShouldReturnFalse_WhenStopIsNotRequested()
    {
        using PartitionChannel channel = CreateChannel();
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>(), CancellationToken.None);
        channel.StartReading(incarnation);

        channel.CancelReading();
        await incarnation.RunAsync(() => Task.CompletedTask);
        await incarnation.Dead.WaitAsync(Timeout);

        channel.IsStoppedAndDead.ShouldBeFalse();
    }

    [Fact]
    public void CheckStoredOffset_ShouldReturnFirstUnresolvedOffsetOfPartition_WhenOffsetIsPastIt()
    {
        using PartitionChannel channel = CreateChannel();
        channel.TrackRecord(new TopicPartitionOffset("topic", 0, 10));
        channel.TrackRecord(new TopicPartitionOffset("topic", 0, 11));
        channel.TrackRecord(new TopicPartitionOffset("topic", 1, 20));

        channel.CheckStoredOffset(new TopicPartitionOffset("topic", 0, 10)).ShouldBeNull();
        channel.CheckStoredOffset(new TopicPartitionOffset("topic", 1, 21)).ShouldBe(20);

        channel.ResolveRecords([Message(0, 10), Message(1, 20)]);

        channel.CheckStoredOffset(new TopicPartitionOffset("topic", 0, 11)).ShouldBeNull();
        channel.CheckStoredOffset(new TopicPartitionOffset("topic", 0, 12)).ShouldBe(11);
        channel.CheckStoredOffset(new TopicPartitionOffset("topic", 1, 21)).ShouldBeNull();
    }

    [Fact]
    public void ResolveRecordsAndCheckStoredOffset_ShouldIgnorePartition_WhenNoRecordIsTracked()
    {
        using PartitionChannel channel = CreateChannel();

        Should.NotThrow(() => channel.ResolveRecords([Message(0, 10)]));

        channel.CheckStoredOffset(new TopicPartitionOffset("topic", 0, 11)).ShouldBeNull();
    }

    private static BrokerMessage Message(int partition, long offset) => new(new KafkaOffset("topic", partition, offset));

    private static PartitionChannel CreateChannel() => new(10, new TopicPartition("topic", 0), Substitute.For<ISilverbackLogger>());
}
