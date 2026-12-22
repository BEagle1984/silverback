// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class BatchProcessingTests
{
    private static readonly byte[] Chunk = "chunk"u8.ToArray();

    // The processing of the batch, either closed or waiting for the missing chunks of a message, is canceled while its channel is ending, so
    // that the batch is consumed again: the message skipped by the error policies in the meantime must not commit it. The channels are told
    // to stop one after the other, and the token passed to the subscribers is canceled only once they all were
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_ShouldNotCommitCanceledBatch_WhenFollowingMessageIsSkippedWhileChannelsAreStopping(bool isBatchClosed)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TaskCompletionSource[] processingCanceled =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];
        TaskCompletionSource messagesReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HeldMessageConsumerBehavior holdingBehavior = new(messagesReleased.Task);
        int readyBatchesCount = 0;
        string? firstStoppingMessage = null;
        bool isSkippedWhileStopping = false;
        LogEventsCollector logEventsCollector = new(OnLogged);

        // Both partitions are in the same state, whichever is stopped first: block the stop of the second one until the first one canceled
        // its batch and skipped the message
        void OnLogged(LogEventsCollector collector, string message)
        {
            if (!message.StartsWith("Stopping processing loop of channel", StringComparison.Ordinal) ||
                Interlocked.CompareExchange(ref firstStoppingMessage, message, null) is not { } firstMessage ||
                firstMessage == message)
            {
                return;
            }

            processingCanceled[firstMessage.Contains($"{DefaultTopicName}[0]", StringComparison.Ordinal) ? 0 : 1].TrySetResult();
            bool isBatchAborted = SpinWait.SpinUntil(() => collector.ContainsSequenceAborted("BatchSequence batch-"), timeout);
            messagesReleased.TrySetResult();

            // Both messages, since the one of the partition that isn't stopping yet might be the first to complete
            isSkippedWhileStopping = SpinWait.SpinUntil(() => holdingBehavior.CompletedCount == 2, timeout) && isBatchAborted;
        }

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => ConfigureCanceledBatchConsumer(consumer.CommitOffsetEach(1), isBatchClosed)))
            .AddDelegateSubscriber<IAsyncEnumerable<IInboundEnvelope<BinaryMessage>>, CancellationToken>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(holdingBehavior)
            .AddSingletonBrokerBehavior<FailingMessageConsumerBehavior>());

        async Task HandleBatchAsync(IAsyncEnumerable<IInboundEnvelope<BinaryMessage>> batch, CancellationToken cancellationToken)
        {
            int partition = -1;

            await foreach (IInboundEnvelope<BinaryMessage> envelope in batch)
            {
                partition = envelope.GetKafkaOffset().TopicPartition.Partition.Value;
                await ReadChunkAsync(envelope.Message!);

                if (isBatchClosed)
                    continue;

                Interlocked.Increment(ref readyBatchesCount);
                await ReadChunkAsync(envelope.Message!);
            }

            Interlocked.Increment(ref readyBatchesCount);
            await processingCanceled[partition].Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

            throw new OperationCanceledException("Canceled.");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer[] producers = [GetPartitionProducer(0), GetPartitionProducer(1)];

        foreach (IProducer producer in producers)
        {
            await producer.RawProduceAsync(Chunk, HeadersHelper.GetChunkHeaders("1", 0, isBatchClosed ? 1 : 3));
        }

        await AsyncTestingUtil.WaitAsync(() => readyBatchesCount == 2, timeout);
        readyBatchesCount.ShouldBe(2);

        foreach (IProducer producer in producers)
        {
            await producer.RawProduceAsync(
                Chunk,
                [
                    new MessageHeader(HeldMessageConsumerBehavior.HeaderName, "true"),
                    new MessageHeader(FailingMessageConsumerBehavior.HeaderName, "true")
                ]);
        }

        await AsyncTestingUtil.WaitAsync(() => holdingBehavior.HeldCount == 2, timeout);
        holdingBehavior.HeldCount.ShouldBe(2);

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        isSkippedWhileStopping.ShouldBeTrue();
        logEventsCollector.GetStoredKafkaOffsets().ShouldBeEmpty();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
    }

    // The offset of a revoked partition can't be committed anymore, but the commit of the discarded message (e.g. a chunk received without the
    // previous ones) could still write it to the client side offset store
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_ShouldNotStoreOffsetOfCanceledBatchClientSide_WhenFollowingChunkIsDiscardedDuringRevocation(bool isBatchClosed)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource batchReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource messagesReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HeldMessageConsumerBehavior holdingBehavior = new(messagesReleased.Task);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                .AddInMemoryKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => ConfigureCanceledBatchConsumer(
                    consumer
                        .DisableOffsetsCommit()
                        .StoreOffsetsClientSide(offsetStore => offsetStore.UseMemory()),
                    isBatchClosed)))
            .AddDelegateSubscriber<IAsyncEnumerable<IInboundEnvelope<BinaryMessage>>>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(holdingBehavior));

        async Task HandleBatchAsync(IAsyncEnumerable<IInboundEnvelope<BinaryMessage>> batch)
        {
            await foreach (IInboundEnvelope<BinaryMessage> envelope in batch)
            {
                if (envelope.GetKafkaOffset().TopicPartition.Partition == 1)
                    throw new TimeoutException("Retry!");

                await ReadChunkAsync(envelope.Message!);

                if (isBatchClosed)
                    continue;

                batchReady.TrySetResult();
                await ReadChunkAsync(envelope.Message!);
            }

            batchReady.TrySetResult();
            await processingCanceled.Task.WaitAsync(TimeSpan.FromSeconds(30));

            throw new OperationCanceledException("Canceled.");
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = GetPartitionProducer(0);
        await producer.RawProduceAsync(Chunk, HeadersHelper.GetChunkHeaders("1", 0, isBatchClosed ? 1 : 3));
        await GetPartitionProducer(1).RawProduceAsync(Chunk, HeadersHelper.GetChunkHeaders("1", 0, 1));
        await batchReady.Task.WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryDelayWaiting, timeout);
        logEventsCollector.ContainsRetryDelayWaiting().ShouldBeTrue();

        await producer.RawProduceAsync(
            Chunk,
            [.. HeadersHelper.GetChunkHeaders("2", 1, 3), new MessageHeader(HeldMessageConsumerBehavior.HeaderName, "true")]);
        await AsyncTestingUtil.WaitAsync(() => holdingBehavior.HeldCount == 1, timeout);
        holdingBehavior.HeldCount.ShouldBe(1);

        // The revocation interrupts the retry delay in the other partition once the reading of both partitions was canceled, then waits for the
        // batch and the held message
        Task rebalance = Task.Run(DefaultConsumerGroup.Rebalance);
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryProcessing, timeout);
        logEventsCollector.ContainsRetryProcessing().ShouldBeTrue();
        processingCanceled.SetResult();
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.ContainsSequenceAborted("BatchSequence batch-"), timeout);
        logEventsCollector.ContainsSequenceAborted("BatchSequence batch-").ShouldBeTrue();
        holdingBehavior.CompletedCount.ShouldBe(0);

        messagesReleased.SetResult();
        await AsyncTestingUtil.WaitAsync(() => holdingBehavior.CompletedCount > 0, timeout);
        holdingBehavior.CompletedCount.ShouldBeGreaterThan(0);

        Host.ServiceProvider
            .GetRequiredService<IKafkaOffsetStoreFactory>()
            .GetStore(consumer.Configuration.ClientSideOffsetStore!, Host.ServiceProvider)
            .GetStoredOffsets(DefaultGroupId)
            .ShouldBeEmpty();

        await rebalance.WaitAsync(timeout);
    }

    private static void ConfigureCanceledBatchConsumer(KafkaConsumerConfigurationBuilder consumer, bool isBatchClosed) => consumer
        .WithGroupId(DefaultGroupId)
        .Consume<BinaryMessage>(endpoint => endpoint
            .ConsumeFrom(DefaultTopicName)
            .EnableBatchProcessing(10, isBatchClosed ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromMinutes(10))
            .OnError(policy => policy
                .Retry(retry => retry.ApplyTo<TimeoutException>().WithInterval(TimeSpan.FromMinutes(1)))
                .ThenSkip(skip => skip.ApplyTo<InvalidOperationException>())));

    private static Task ReadChunkAsync(BinaryMessage message) => message.Content!.ReadExactlyAsync(new byte[Chunk.Length]).AsTask();

    private IProducer GetPartitionProducer(int partition) => Helper.GetProducer(producer => producer
        .WithBootstrapServers("PLAINTEXT://e2e")
        .Produce<BinaryMessage>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition)));

    // Holds the marked messages before they are processed, until they are released
    private sealed class HeldMessageConsumerBehavior : IConsumerBehavior
    {
        public const string HeaderName = "x-test-hold";

        private readonly Task _released;

        private int _heldCount;

        private int _completedCount;

        public HeldMessageConsumerBehavior(Task released)
        {
            _released = released;
        }

        public int HeldCount => _heldCount;

        // The messages completely handled, transaction and error policies included
        public int CompletedCount => _completedCount;

        public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1;

        public async ValueTask HandleAsync(
            ConsumerPipelineContext context,
            ConsumerBehaviorHandler next,
            CancellationToken cancellationToken)
        {
            if (!context.Envelope.Headers.Contains(HeaderName))
            {
                await next(context, cancellationToken);
                return;
            }

            Interlocked.Increment(ref _heldCount);
            await _released.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            await next(context, cancellationToken);
            Interlocked.Increment(ref _completedCount);
        }
    }

    // Fails the marked messages before they are added to a sequence
    private sealed class FailingMessageConsumerBehavior : IConsumerBehavior
    {
        public const string HeaderName = "x-test-fail";

        public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 1;

        public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken) =>
            context.Envelope.Headers.Contains(HeaderName)
                ? throw new InvalidOperationException("Test failure.")
                : next(context, cancellationToken);
    }
}
