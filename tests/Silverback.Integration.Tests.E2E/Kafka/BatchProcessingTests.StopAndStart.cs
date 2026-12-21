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
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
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
}
