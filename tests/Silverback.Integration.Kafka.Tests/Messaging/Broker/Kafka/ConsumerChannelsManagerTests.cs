// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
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
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ConsumerChannelsManagerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopReadingAsync_ShouldDiscardBufferedRecordsBeforeReassignment(bool processPartitionsIndependently)
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, processPartitionsIndependently);
        using ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        TopicPartition partition = new("topic", 0);
        using CancellationTokenSource pollingCancellation = new();

        try
        {
            manager.IsReading(partition).ShouldBeFalse();

            manager.StartReading(partition);

            manager.IsReading(partition).ShouldBeTrue();

            manager.Write(CreateRecord(partition, 0), pollingCancellation.Token);
            await behavior.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The first handler is blocked, so these records must remain buffered
            manager.Write(CreateRecord(partition, 1), pollingCancellation.Token);
            manager.Write(CreateRecord(partition, 2), pollingCancellation.Token);

            Task stopping = manager.StopReadingAsync(partition);

            stopping.IsCompleted.ShouldBeFalse();
            manager.IsReading(partition).ShouldBeFalse();
            behavior.Offsets.ShouldBe([0L]);

            behavior.ReleaseFirst.TrySetResult(true);
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));

            manager.IsReading(partition).ShouldBeFalse();
            behavior.Offsets.ShouldBe([0L]);
            pollingCancellation.IsCancellationRequested.ShouldBeFalse();

            // Reassignment starts an empty channel. Kafka redelivers the discarded records.
            manager.StartReading(partition);
            manager.Write(CreateRecord(partition, 1), pollingCancellation.Token);
            manager.Write(CreateRecord(partition, 2), pollingCancellation.Token);
            manager.Write(CreateRecord(partition, 3), pollingCancellation.Token);
            await behavior.LastProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await manager.StopReadingAsync(partition).WaitAsync(TimeSpan.FromSeconds(5));

            behavior.Offsets.ShouldBe([0L, 1L, 2L, 3L]);
            pollingCancellation.IsCancellationRequested.ShouldBeFalse();
        }
        finally
        {
            behavior.ReleaseFirst.TrySetResult(true);
            await manager.StopReadingAsync().WaitAsync(TimeSpan.FromSeconds(5));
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

        manager.StartReading(partition);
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
        manager.Write(consumeResult, CancellationToken.None);

        // The reader ends without waiting for the stop to cancel the reading
        await channel.ReadTask.WaitAsync(TimeSpan.FromSeconds(5));

        channel.ReadCancellationToken.IsCancellationRequested.ShouldBeFalse();
        behavior.Offsets.ShouldBeEmpty();
        callbacksInvoker.DidNotReceiveWithAnyArgs().Invoke<IKafkaPartitionEofCallback>(null!);

        await manager.StopReadingAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_ShouldDropRecord_WhenPollingIsCanceledAndChannelIsNotStopping(bool processPartitionsIndependently)
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, processPartitionsIndependently);
        using ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        TopicPartition partition = new("topic", 0);
        using CancellationTokenSource pollingCancellation = new();
        using CancellationTokenSource canceledPolling = new();
        await canceledPolling.CancelAsync();

        try
        {
            manager.StartReading(partition);

            // A restarted channel must not buffer the record returned by the stopping poll ahead of the replayed records
            manager.Write(CreateRecord(partition, 0), canceledPolling.Token);
            await Task.WhenAny(behavior.FirstStarted.Task, Task.Delay(TimeSpan.FromMilliseconds(200)));

            behavior.Offsets.ShouldBeEmpty();

            manager.Write(CreateRecord(partition, 1), pollingCancellation.Token);
            manager.Write(CreateRecord(partition, 2), pollingCancellation.Token);
            manager.Write(CreateRecord(partition, 3), pollingCancellation.Token);
            await behavior.LastProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await manager.StopReadingAsync(partition).WaitAsync(TimeSpan.FromSeconds(5));

            behavior.Offsets.ShouldBe([1L, 2L, 3L]);
        }
        finally
        {
            behavior.ReleaseFirst.TrySetResult(true);
            await manager.StopReadingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_ShouldForwardEndOfPartition_WhenPollingIsCanceledAndChannelIsNotStopping(bool processPartitionsIndependently)
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, processPartitionsIndependently);

        TaskCompletionSource<bool> endOfPartitionReported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        callbacksInvoker
            .When(invoker => invoker.Invoke(
                Arg.Any<Action<IKafkaPartitionEofCallback>>(),
                Arg.Any<IServiceProvider?>(),
                Arg.Any<bool>()))
            .Do(_ => endOfPartitionReported.TrySetResult(true));

        using ConsumerChannelsManager manager = new(consumer, callbacksInvoker, Substitute.For<ISilverbackLogger>());

        TopicPartition partition = new("topic", 0);
        using CancellationTokenSource canceledPolling = new();
        await canceledPolling.CancelAsync();

        try
        {
            manager.StartReading(partition);

            // Unlike a record, the end of partition isn't consumed again after the restart seek
            manager.Write(
                new ConsumeResult<byte[]?, byte[]?>
                {
                    IsPartitionEOF = true,
                    TopicPartitionOffset = new TopicPartitionOffset(partition, 1)
                },
                canceledPolling.Token);

            (await endOfPartitionReported.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        }
        finally
        {
            await manager.StopReadingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_ShouldNotProcessRecord_WhenPollingIsCanceledAndChannelIsStopping(bool processPartitionsIndependently)
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, processPartitionsIndependently);
        using ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        TopicPartition partition = new("topic", 0);
        using CancellationTokenSource pollingCancellation = new();

        try
        {
            manager.StartReading(partition);
            manager.Write(CreateRecord(partition, 0), pollingCancellation.Token);
            await behavior.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task stopping = manager.StopReadingAsync(partition);
            await pollingCancellation.CancelAsync();

            // The stopping channel takes the record returned by the canceled poll and discards it with its buffer
            manager.Write(CreateRecord(partition, 1), pollingCancellation.Token);

            stopping.IsCompleted.ShouldBeFalse();

            behavior.ReleaseFirst.TrySetResult(true);
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));

            behavior.Offsets.ShouldBe([0L]);
        }
        finally
        {
            behavior.ReleaseFirst.TrySetResult(true);
            await manager.StopReadingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StopReadingAsync_ShouldReturnCompletedTask_WhenPartitionHasNoChannel()
    {
        BlockingBehavior behavior = new();
        using KafkaConsumer consumer = await CreateStartedConsumerAsync(behavior, true);
        using ConsumerChannelsManager manager = new(
            consumer,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<ISilverbackLogger>());

        TopicPartition readPartition = new("topic", 0);
        TopicPartition otherPartition = new("topic", 1);

        try
        {
            manager.StartReading(readPartition);

            Task stopping = manager.StopReadingAsync(otherPartition);

            stopping.ShouldBeSameAs(Task.CompletedTask);
            manager.IsReading(readPartition).ShouldBeTrue();
            manager.GetChannel(otherPartition).ShouldBeNull();
        }
        finally
        {
            await manager.StopReadingAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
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
        Should.Throw<ObjectDisposedException>(() => manager.Write(CreateRecord(new TopicPartition("topic", 0), 0), CancellationToken.None));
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
        client.Initialized.Returns(new AsyncEvent<BrokerClient>());
        client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        client.Status.Returns(ClientStatus.Initialized);
        client.Assignment.Returns([]);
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
