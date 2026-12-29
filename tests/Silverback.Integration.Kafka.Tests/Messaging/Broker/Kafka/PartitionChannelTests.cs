// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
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
    public void ResolveRecords_ShouldResolveRecordsInTrackerOfEachPartition()
    {
        using PartitionChannel channel = CreateChannel();
        ResolvedPrefixTracker tracker0 = CreateTracker(10, 11);
        ResolvedPrefixTracker tracker1 = CreateTracker(20);
        channel.SetTracker(new TopicPartition("topic", 0), tracker0);
        channel.SetTracker(new TopicPartition("topic", 1), tracker1);

        channel.GetTracker(new TopicPartition("topic", 0)).ShouldBe(tracker0);
        channel.TrackedPartitions.ShouldBe([new TopicPartition("topic", 0), new TopicPartition("topic", 1)], true);

        channel.ResolveRecords([Message(0, 10), Message(1, 20)]);

        tracker0.Prefix.Value.ShouldBe(11);
        tracker1.Prefix.Value.ShouldBe(21);

        channel.ResolveRecord(new KafkaOffset("topic", 0, 11));

        tracker0.Prefix.Value.ShouldBe(12);
    }

    [Fact]
    public void ResolveRecords_ShouldIgnorePartition_WhenNoRecordIsWritten()
    {
        using PartitionChannel channel = CreateChannel();

        Should.NotThrow(() => channel.ResolveRecords([Message(0, 10)]));

        channel.GetTracker(new TopicPartition("topic", 0)).ShouldBeNull();
        channel.TrackedPartitions.ShouldBeEmpty();
    }

    private static ResolvedPrefixTracker CreateTracker(params long[] offsets)
    {
        ResolvedPrefixTracker tracker = new(Offset.Unset);

        foreach (long offset in offsets)
        {
            tracker.Track(offset);
        }

        return tracker;
    }

    private static BrokerMessage Message(int partition, long offset) => new(new KafkaOffset("topic", partition, offset));

    private static PartitionChannel CreateChannel() => new(10, new TopicPartition("topic", 0), Substitute.For<ISilverbackLogger>());
}
