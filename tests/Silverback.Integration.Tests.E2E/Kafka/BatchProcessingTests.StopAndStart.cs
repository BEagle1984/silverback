// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class BatchProcessingTests
{
    [Fact]
    public async Task Batch_ShouldBeConsumedAgainFromFirstMessage_WhenConsumerIsStoppedAndRestarted()
    {
        TestingCollection<List<int>> completedBatches = [];
        int enumeratedCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(10))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<int> batchMessages = [];

            try
            {
                await foreach (TestEventOne message in batch)
                {
                    batchMessages.Add(int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture));
                    Interlocked.Increment(ref enumeratedCount);
                }

                completedBatches.Add(batchMessages);
            }
            catch (OperationCanceledException)
            {
                // The batch is aborted when the consumer is stopped
            }
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)));

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await AsyncTestingUtil.WaitAsync(() => enumeratedCount == 5);
        enumeratedCount.ShouldBe(5);

        await consumer.StopAsync();
        await consumer.StartAsync();

        for (int i = 5; i < 10; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        completedBatches.Count.ShouldBe(1);
        completedBatches[0].ShouldBe([0, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
        DefaultConsumerGroup.GetCommittedOffset(new TopicPartition(DefaultTopicName, 0))!.Offset.Value.ShouldBe(10);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("reconnect")]
    [InlineData("failure in another partition")]
    public async Task Batch_ShouldBeConsumedAgain_WhenSubscriberReturnsBecauseConsumerIsStopping(string scenario)
    {
        // The batch can be aborted by the stopped reader before the subscriber returns. The opposite order is covered by SequenceBaseTests.
        TestingCollection<List<int>> completedBatches = [];
        int enumeratedCount = 0;
        int failuresCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(new TopicPartition(DefaultTopicName, 0), new TopicPartition(DefaultTopicName, 1))
                        .EnableBatchProcessing(5))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            List<int> batchMessages = [];

            try
            {
                await foreach (TestEventOne message in batch.WithCancellation(cancellationToken))
                {
                    if (message.ContentEventOne == "fail" && Interlocked.Increment(ref failuresCount) == 1)
                        throw new InvalidOperationException("Processing failed.");

                    if (message.ContentEventOne == "fail")
                        continue;

                    batchMessages.Add(int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture));
                    Interlocked.Increment(ref enumeratedCount);
                }

                completedBatches.Add(batchMessages);
            }
            catch (OperationCanceledException)
            {
                // Returns normally, expecting the incomplete batch to be consumed again
            }
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, 0)));
        IProducer otherPartitionProducer = Helper.GetProducer(configuration => configuration
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, 1)));

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await AsyncTestingUtil.WaitAsync(() => enumeratedCount == 3);
        enumeratedCount.ShouldBe(3);

        switch (scenario)
        {
            case "stop":
                await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
                await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                break;
            case "reconnect":
                await consumer.TriggerReconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                break;
            default:
                await otherPartitionProducer.ProduceAsync(new TestEventOne { ContentEventOne = "fail" });
                await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);
                DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
                await consumer.Client.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                break;
        }

        for (int i = 3; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 5);

        completedBatches.Count.ShouldBe(1);
        completedBatches[0].ShouldBe([0, 1, 2, 3, 4]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("reconnect")]
    [InlineData("rebalance")]
    public async Task Batch_ShouldBeConsumedAgainOnlyOnceSubscriberReturns_WhenSubscriberIgnoresCancellation(string scenario)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<List<int>> completedBatches = [];
        int enumeratedCount = 0;
        int batchesCount = 0;
        int activeBatchesCount = 0;
        int overlappingBatchesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(5))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<int> batchMessages = [];
            Interlocked.Increment(ref batchesCount);

            if (Interlocked.Increment(ref activeBatchesCount) > 1)
                Interlocked.Increment(ref overlappingBatchesCount);

            try
            {
                await foreach (TestEventOne message in batch)
                {
                    batchMessages.Add(int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture));
                    Interlocked.Increment(ref enumeratedCount);
                }

                completedBatches.Add(batchMessages);
            }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult();
                await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                Interlocked.Decrement(ref activeBatchesCount);
            }
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await AsyncTestingUtil.WaitAsync(() => enumeratedCount == 3, timeout);
        enumeratedCount.ShouldBe(3);

        Task reconnecting = Task.CompletedTask;

        switch (scenario)
        {
            case "stop":
                // Neither of them waits for the processing
                await consumer.StopAsync(false).AsTask().WaitAsync(timeout);
                await consumer.StartAsync().AsTask().WaitAsync(timeout);
                break;
            case "reconnect":
                reconnecting = consumer.Client.ReconnectAsync().AsTask();
                break;
            default:
                DefaultConsumerGroup.Rebalance();
                break;
        }

        await canceled.Task.WaitAsync(timeout);

        for (int i = 3; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        // Leave the time to consume the messages again
        await AsyncTestingUtil.WaitAsync(() => batchesCount > 1, TimeSpan.FromMilliseconds(300));
        batchesCount.ShouldBe(1);
        reconnecting.IsCompleted.ShouldBe(scenario != "reconnect");

        // The next owner of the partition could otherwise process its messages already
        logEventsCollector.Count(KafkaLogEvents.PartitionRevoked.EventId).ShouldBe(0);

        released.SetResult();
        await reconnecting.WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 5, timeout);

        completedBatches.Count.ShouldBe(1);
        completedBatches[0].ShouldBe([0, 1, 2, 3, 4]);
        overlappingBatchesCount.ShouldBe(0);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    // The rollback of the next message ends the channel, but its restart is pending as long as the previous batch is being processed
    [Theory]
    [InlineData("stop")]
    [InlineData("rebalance")]
    public async Task Batch_ShouldBeConsumedAgainOnlyOncePreviousBatchIsProcessed_WhenRestartIsPending(string scenario)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource batchReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<int> receivedMessages = [];
        int batchesCount = 0;
        int failuresCount = 0;
        int activeBatchesCount = 0;
        int overlappingBatchesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(10, TimeSpan.FromMilliseconds(200))
                        .OnError(policy => policy.Retry(1)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 1,
                    async (context, next, cancellationToken) =>
                    {
                        // The second message fails once
                        if (context.Envelope.GetKafkaOffset().Offset == 1 && Interlocked.Increment(ref failuresCount) == 1)
                            throw new InvalidOperationException("Retry!");

                        await next(context, cancellationToken);
                    })));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            if (Interlocked.Increment(ref activeBatchesCount) > 1)
                Interlocked.Increment(ref overlappingBatchesCount);

            try
            {
                bool isFirstBatch = Interlocked.Increment(ref batchesCount) == 1;

                await foreach (TestEventOne message in batch)
                {
                    receivedMessages.Add(int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture));
                }

                if (isFirstBatch)
                {
                    batchReady.SetResult();
                    await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeBatchesCount);
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "0" });
        await batchReady.Task.WaitAsync(timeout);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping, timeout);
        logEventsCollector.ContainsChannelStopping().ShouldBeTrue();

        if (scenario == "stop")
        {
            await consumer.StopAsync(false).AsTask().WaitAsync(timeout);
            await consumer.StartAsync().AsTask().WaitAsync(timeout);
        }
        else
        {
            DefaultConsumerGroup.Rebalance();

            // The rebalance is only scheduled when the method returns. The status is reverted once the partition is marked as revoked.
            await AsyncTestingUtil.WaitAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Started, timeout);
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
        }

        // Leave the time to consume the messages again
        await AsyncTestingUtil.WaitAsync(() => batchesCount > 1, TimeSpan.FromMilliseconds(300));
        batchesCount.ShouldBe(1);
        logEventsCollector.Count(KafkaLogEvents.PartitionRevoked.EventId).ShouldBe(0);

        released.SetResult();
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        // The commit of the first batch is refused once the partition is being revoked
        receivedMessages.ShouldBe(scenario == "stop" ? [0, 1, 2] : [0, 0, 1, 2]);
        overlappingBatchesCount.ShouldBe(0);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }
}
