// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class BatchProcessingTests : MqttTests
{
    public BatchProcessingTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    public async Task Batch_ShouldConsumeAndAcknowledgeInBatch(MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        TestingCollection<List<TestEventOne>> receivedBatches = [];
        int completedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithQualityOfServiceLevel(qualityOfServiceLevel))
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithQualityOfServiceLevel(qualityOfServiceLevel)
                        .EnableBatchProcessing(10, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<TestEventOne> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in batch)
            {
                list.Add(message);
            }

            Interlocked.Increment(ref completedBatches);
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 15; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await AsyncTestingUtil.WaitAsync(() => receivedBatches.Sum(batch => batch.Count) == 15 && completedBatches == 1);

        receivedBatches.Count.ShouldBe(2);
        receivedBatches[0].Count.ShouldBe(10);
        receivedBatches[1].Count.ShouldBe(5);
        completedBatches.ShouldBe(1);

        // The messages of the incomplete batch aren't acknowledged yet
        await AsyncTestingUtil.WaitAsync(() => DefaultClientSession.GetPendingMessagesCount() == 5);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(5);

        for (int i = 16; i <= 20; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.Count.ShouldBe(2);
        receivedBatches.SelectMany(batch => batch).Select(message => message.ContentEventOne)
            .ShouldBe(Enumerable.Range(1, 20).Select(i => $"{i}"));
        completedBatches.ShouldBe(2);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Batch_ShouldCreateConcurrentBatches_WhenProcessingInParallel()
    {
        TestingCollection<List<TestEventOne>> receivedBatches = [];
        TaskCompletionSource<bool> allBatchesStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int startedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .EnableParallelProcessing(3)
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(4, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<TestEventOne> list = [];
            receivedBatches.Add(list);

            if (Interlocked.Increment(ref startedBatches) == 3)
                allBatchesStarted.TrySetResult(true);

            // The batches are processed concurrently: none completes before all are started
            await allBatchesStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await foreach (TestEventOne message in batch)
            {
                list.Add(message);
            }
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 12; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.Count.ShouldBe(3);
        receivedBatches.ShouldAllBe(batch => batch.Count == 4);

        // The messages are spread round-robin across the parallel batches
        receivedBatches.Select(batch => batch.Select(message => int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture)).ToArray())
            .OrderBy(batch => batch[0])
            .ShouldBe([[1, 4, 7, 10], [2, 5, 8, 11], [3, 6, 9, 12]]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    public async Task Batch_ShouldReplayBatchInOrder_WhenRetryPolicyIsApplied(MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        TestingCollection<List<string?>> receivedBatches = [];
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithQualityOfServiceLevel(qualityOfServiceLevel))
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithQualityOfServiceLevel(qualityOfServiceLevel)
                        .EnableBatchProcessing(5, TimeSpan.FromMinutes(5))
                        .OnError(policy => policy.Retry(2)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in batch)
            {
                list.Add(message.ContentEventOne);

                // Fail the first two attempts in the middle of the first batch
                if (message.ContentEventOne == "3" && Interlocked.Increment(ref tryCount) <= 2)
                    throw new InvalidOperationException("Retry!");
            }
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 10; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.Count.ShouldBe(4);
        receivedBatches[0].ShouldBe(["1", "2", "3"]);
        receivedBatches[1].ShouldBe(["1", "2", "3"]);
        receivedBatches[2].ShouldBe(["1", "2", "3", "4", "5"]);
        receivedBatches[3].ShouldBe(["6", "7", "8", "9", "10"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Batch_ShouldReplayOnlyFailedBatch_WhenRetryPolicyIsAppliedWhileProcessingInParallel()
    {
        TestingCollection<List<int>> receivedBatches = [];
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .EnableParallelProcessing(2)
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5))
                        .OnError(policy => policy.Retry(1)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<int> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in batch)
            {
                list.Add(int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture));

                // Fail the first attempt of the batch of the second channel
                if (message.ContentEventOne == "4" && Interlocked.Increment(ref tryCount) == 1)
                    throw new InvalidOperationException("Retry!");
            }
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 6; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.Where(batch => batch[0] == 1).ShouldHaveSingleItem().ShouldBe([1, 3, 5]);
        receivedBatches.Where(batch => batch[0] == 2).Select(batch => batch.ToArray()).ShouldBe([[2, 4], [2, 4, 6]]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Batch_ShouldSkipBatch_WhenSkipPolicyIsApplied()
    {
        TestingCollection<List<string?>> receivedBatches = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5))
                        .OnError(policy => policy.Skip()))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in batch)
            {
                list.Add(message.ContentEventOne);

                if (message.ContentEventOne == "3")
                    throw new InvalidOperationException("Skip!");
            }
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 6; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.Count.ShouldBe(2);
        receivedBatches[0].ShouldBe(["1", "2", "3"]);
        receivedBatches[1].ShouldBe(["4", "5", "6"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Batch_ShouldAcknowledgeSkippedMessageAfterBatch_WhenBatchIsPending()
    {
        TestingCollection<List<string?>> receivedBatches = [];
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback>();
        callback.OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>()).Returns(Task.CompletedTask);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5))
                        .OnError(policy => policy.Skip()))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in batch)
            {
                list.Add(message.ContentEventOne);
            }
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });

        // Not deserializable: skipped while the batch is pending
        await producer.RawProduceAsync("not json"u8.ToArray());

        // Its acknowledgment is held back by the first message
        await AsyncTestingUtil.WaitAsync(() => callback.ReceivedCalls().Any());
        await callback.Received(1).OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.ShouldHaveSingleItem().ShouldBe(["1", "2", "3"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Batch_ShouldAcknowledgeIgnoredUnhandledMessages()
    {
        TestingCollection<List<TestEventOne>> receivedBatches = [];
        int completedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName))
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(2, TimeSpan.FromMinutes(5))
                        .IgnoreUnhandledMessages())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<TestEventOne> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in batch)
            {
                list.Add(message);
            }

            Interlocked.Increment(ref completedBatches);
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventTwo { ContentEventTwo = "Unhandled message" });
        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventTwo { ContentEventTwo = "Unhandled message" });
        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.Count.ShouldBe(2);
        receivedBatches[0].Count.ShouldBe(2);
        receivedBatches[1].Count.ShouldBe(2);
        completedBatches.ShouldBe(2);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_ShouldAcknowledgeOnlyIgnoredMessages_WhenThereIsNoSubscriber(bool isIgnored)
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(endpoint =>
                    {
                        endpoint
                            .ConsumeFrom(DefaultTopicName)
                            .WithAtLeastOnceQoS()
                            .EnableBatchProcessing(2, TimeSpan.FromMinutes(5));

                        if (isIgnored)
                            endpoint.IgnoreUnhandledMessages();
                    }))));

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IClientSession session = DefaultClientSession;

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        if (isIgnored)
            await Helper.WaitUntilAllMessagesAreConsumedAsync();
        else
            await AsyncTestingUtil.WaitAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped);

        consumer.StatusInfo.Status.ShouldBe(isIgnored ? ConsumerStatus.Consuming : ConsumerStatus.Stopped);
        session.GetPendingMessagesCount().ShouldBe(isIgnored ? 0 : 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_ShouldBeAcknowledgedAndNextOneProcessed_WhenDroppedByCustomBehavior(bool isChunked)
    {
        TestingCollection<string?> received = [];
        int batchesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(1))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.Publisher - 1,
                    (context, next, cancellationToken) => Interlocked.Increment(ref batchesCount) % 2 == 1
                        ? ValueTask.CompletedTask
                        : next(context, cancellationToken))));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne message in batch)
            {
                received.Add(message.ContentEventOne);
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 4; i++)
        {
            TestEventOne message = new() { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) };

            if (!isChunked)
            {
                await producer.ProduceAsync(message);
                continue;
            }

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
            byte[][] chunks = [payload[..10], payload[10..]];

            for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
            {
                MessageHeader[] headers = HeadersHelper.GetChunkHeaders("", chunkIndex, chunks.Length, typeof(TestEventOne));
                await producer.RawProduceAsync(
                    chunks[chunkIndex],
                    [.. headers, new MessageHeader(MqttMessageHeaders.ChunkMessageId, message.ContentEventOne)]);
            }
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        received.ShouldBe(["1", "3"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }
}
