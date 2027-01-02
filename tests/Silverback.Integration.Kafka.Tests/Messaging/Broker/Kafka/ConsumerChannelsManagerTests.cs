// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ConsumerChannelsManagerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unregister_ShouldAllowReassignment_WhenBufferedRecordsWereDiscarded(bool processPartitionsIndependently)
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, processPartitionsIndependently);
        using ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        TopicPartition partition = new("topic", 0);

        try
        {
            manager.GetChannel(partition).ShouldBeNull();
            manager.GetRegisteredChannels().ShouldBeEmpty();

            manager.StartReading(partition, new SubscribersCancellation(), consumer.RequestHandler.ProcessingToken);

            PartitionChannel channel = manager.GetChannel(partition).ShouldNotBeNull();
            manager.GetRegisteredChannels().ShouldBe([channel]);
            manager.Write(channel, CreateRecord(partition, 0)).ShouldBeTrue();
            await behavior.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The first handler is blocked, so these records must remain buffered
            manager.Write(channel, CreateRecord(partition, 1)).ShouldBeTrue();
            manager.Write(channel, CreateRecord(partition, 2)).ShouldBeTrue();

            Task stopping = EndChannelsAsync(consumer, manager);

            // The channel is registered until it's dead
            stopping.IsCompleted.ShouldBeFalse();
            manager.GetChannel(partition).ShouldBeSameAs(channel);
            channel.IsEnding.ShouldBeTrue();

            behavior.ReleaseFirst.TrySetResult(true);
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));

            behavior.Offsets.ShouldBe([0L]);

            manager.Unregister(channel);

            manager.GetChannel(partition).ShouldBeNull();

            // Reassignment starts an empty channel. Kafka redelivers the discarded records.
            manager.StartReading(partition, new SubscribersCancellation(), consumer.RequestHandler.ProcessingToken);
            PartitionChannel nextChannel = manager.GetChannel(partition).ShouldNotBeNull();
            manager.Write(nextChannel, CreateRecord(partition, 1)).ShouldBeTrue();
            manager.Write(nextChannel, CreateRecord(partition, 2)).ShouldBeTrue();
            manager.Write(nextChannel, CreateRecord(partition, 3)).ShouldBeTrue();
            await behavior.LastProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Another channel is registered for the partition already
            manager.Unregister(channel);

            manager.GetChannel(partition).ShouldBeSameAs(nextChannel);
            behavior.Offsets.ShouldBe([0L, 1L, 2L, 3L]);
        }
        finally
        {
            behavior.ReleaseFirst.TrySetResult(true);
            await EndChannelsAsync(consumer, manager).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_ShouldNotProcessRecord_WhenStopIsRequestedWhileWaitingForIt(bool isEndOfPartition)
    {
        BlockingBehavior behavior = new();
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        SilverbackLoggerSubstitute<ConsumerChannelsManager> logger = new();
        const string readingMessage = "Reading channel topic[0] | ConsumerName: consumer";
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, true);
        using ConsumerChannelsManager manager = new(consumer, callbacksInvoker, logger);
        TopicPartition partition = new("topic", 0);
        ConsumeResult<byte[]?, byte[]?> consumeResult = isEndOfPartition
            ? new ConsumeResult<byte[]?, byte[]?> { IsPartitionEOF = true, TopicPartitionOffset = new TopicPartitionOffset(partition, 0) }
            : CreateRecord(partition, 0);

        manager.StartReading(partition, new SubscribersCancellation(), consumer.RequestHandler.ProcessingToken);
        PartitionChannel channel = manager.GetChannel(partition).ShouldNotBeNull();

        // The reader already checked whether the stop is requested
        await AsyncTestingUtil.WaitAsync(
            () =>
            {
                logger.Received(LogLevel.Trace, null, readingMessage);

                return true;
            },
            TimeSpan.FromSeconds(5));
        logger.Received(LogLevel.Trace, null, readingMessage);

        // E.g. a batch that failed after its max wait time
        channel.Incarnation.ShouldNotBeNull().RequestStop();
        manager.Write(channel, consumeResult).ShouldBeTrue();

        // The reader ends without waiting for the consumer to be stopped. Not awaited, since its continuations run in the reader itself and
        // a failed assertion would dispose the manager from there, waiting forever.
        await AsyncTestingUtil.WaitAsync(() => channel.Incarnation.Dead.IsCompleted, TimeSpan.FromSeconds(5));
        channel.Incarnation.Dead.IsCompleted.ShouldBeTrue();

        behavior.Offsets.ShouldBeEmpty();
        await callbacksInvoker.DidNotReceiveWithAnyArgs().InvokeAsync<IKafkaPartitionEofCallback>(null!);

        await EndChannelsAsync(consumer, manager).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_ShouldReturnFalse_WhenChannelIsEnding(bool isEndOfPartition)
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, true);
        using ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        TopicPartition partition = new("topic", 0);

        try
        {
            manager.StartReading(partition, new SubscribersCancellation(), consumer.RequestHandler.ProcessingToken);
            PartitionChannel channel = manager.GetChannel(partition).ShouldNotBeNull();
            manager.Write(channel, CreateRecord(partition, 0)).ShouldBeTrue();
            await behavior.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            consumer.EndChannel(channel);

            ConsumeResult<byte[]?, byte[]?> consumeResult = isEndOfPartition
                ? new ConsumeResult<byte[]?, byte[]?> { IsPartitionEOF = true, TopicPartitionOffset = new TopicPartitionOffset(partition, 1) }
                : CreateRecord(partition, 1);
            manager.Write(channel, consumeResult).ShouldBeFalse();

            behavior.ReleaseFirst.TrySetResult(true);
            await channel.Incarnation.ShouldNotBeNull().Dead.WaitAsync(TimeSpan.FromSeconds(5));

            behavior.Offsets.ShouldBe([0L]);
        }
        finally
        {
            behavior.ReleaseFirst.TrySetResult(true);
            await EndChannelsAsync(consumer, manager).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StartReading_ShouldRegisterChannelThatDiesAtOnce_WhenStopIsAlreadyRequested()
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, true);
        using ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        TopicPartition partition = new("topic", 0);

        manager.StartReading(partition, new SubscribersCancellation(), new CancellationToken(true));

        PartitionChannel channel = manager.GetChannel(partition).ShouldNotBeNull();
        await channel.Incarnation.ShouldNotBeNull().Dead.WaitAsync(TimeSpan.FromSeconds(5));
        channel.IsEnding.ShouldBeTrue();
        manager.Write(channel, CreateRecord(partition, 0)).ShouldBeFalse();
        behavior.Offsets.ShouldBeEmpty();
    }

    [Fact]
    public void Dispose_ShouldDoNothing_WhenAlreadyDisposed()
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = CreateConsumer(behavior, true);
        ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        manager.Dispose();

        Should.NotThrow(manager.Dispose);
        TopicPartition partition = new("topic", 0);
        using PartitionChannel channel = new(4, partition, Substitute.For<ISilverbackLogger>());
        Should.Throw<ObjectDisposedException>(() => manager.StartReading(partition, new SubscribersCancellation(), CancellationToken.None));
        Should.Throw<ObjectDisposedException>(() => manager.Write(channel, CreateRecord(partition, 0)));
    }

    private static Task EndChannelsAsync(KafkaConsumer consumer, ConsumerChannelsManager manager)
    {
        IReadOnlyCollection<PartitionChannel> channels = manager.GetRegisteredChannels();
        channels.ForEach(consumer.EndChannel);

        return Task.WhenAll(channels.Select(channel => channel.Incarnation.ShouldNotBeNull().Dead));
    }

    // The channels process the messages only while the consumer is started
    private static async Task<KafkaConsumer> CreateStartedConsumerAsync(IConsumerBehavior behavior, bool processPartitionsIndependently)
    {
        KafkaConsumer consumer = CreateConsumer(behavior, processPartitionsIndependently);
        await consumer.StartAsync();

        return consumer;
    }

    private static KafkaConsumer CreateConsumer(IConsumerBehavior behavior, bool processPartitionsIndependently)
    {
        IConfluentConsumerWrapper client = Substitute.For<IConfluentConsumerWrapper>();
        client.Initializing.Returns(new AsyncEvent<BrokerClient>());
        client.Initialized.Returns(new AsyncEvent<BrokerClient>());
        client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        client.Status.Returns(ClientStatus.Initialized);
        client.Consume(Arg.Any<TimeSpan>()).Returns(_ =>
        {
            Thread.Sleep(10);
            return null;
        });

        IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviors.GetBehaviorsList().Returns([behavior]);

        return new KafkaConsumer(
            "consumer",
            client,
            new KafkaConsumerConfiguration
            {
                ProcessPartitionsIndependently = processPartitionsIndependently,
                BackpressureLimit = 4,
                Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
                [
                    new KafkaConsumerEndpointConfiguration
                    {
                        TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>([new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)])
                    }
                ])
            },
            behaviors,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<IKafkaOffsetStoreFactory>(),
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());
    }

    private static ConsumeResult<byte[]?, byte[]?> CreateRecord(TopicPartition partition, long offset) => new()
    {
        TopicPartitionOffset = new TopicPartitionOffset(partition, offset),
        Message = new Message<byte[]?, byte[]?> { Value = [1], Headers = [] }
    };

    private sealed class BlockingBehavior : IConsumerBehavior
    {
        public int SortIndex => 0;

        public ConcurrentQueue<long> Offsets { get; } = new();

        public TaskCompletionSource<bool> FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> LastProcessed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                long offset = ((KafkaOffset)context.Envelope.BrokerMessageIdentifier).Offset;
                Offsets.Enqueue(offset);

                if (offset == 0)
                {
                    FirstStarted.TrySetResult(true);
                    await ReleaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                }

                if (offset == 3)
                    LastProcessed.TrySetResult(true);
            }
        }
    }
}
