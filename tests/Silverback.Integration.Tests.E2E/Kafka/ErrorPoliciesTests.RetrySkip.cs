// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Tests.Integration.E2E.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ErrorPoliciesTests
{
    [Fact]
    public async Task RetryAndSkipPolicies_ShouldSkip_WhenStillFailingAfterRetries()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Retry(10).ThenSkip()))))
            .AddIntegrationSpy()
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessage));

        void HandleMessage(IIntegrationEvent message)
        {
            tryCount++;
            throw new InvalidOperationException("Retry!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        tryCount.ShouldBe(11);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);
    }

    [Fact]
    public async Task RetryAndSkipPolicies_ShouldSkip_WhenChunkedJsonStillFailingAfterRetries()
    {
        int tryCount = 0;
        byte[] rawMessage = DefaultSerializers.Json.SerializeToBytes(new TestEventOne());

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Retry(10).ThenSkip()))))
            .AddIntegrationSpy()
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessage));

        void HandleMessage(IIntegrationEvent message)
        {
            tryCount++;
            throw new InvalidOperationException("Retry!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.RawProduceAsync(
            [.. rawMessage.Take(10)],
            HeadersHelper.GetChunkHeaders("1", 0, typeof(TestEventOne)));
        await producer.RawProduceAsync(
            [.. rawMessage.Skip(10).Take(10)],
            HeadersHelper.GetChunkHeaders("1", 1, typeof(TestEventOne)));
        await producer.RawProduceAsync(
            [.. rawMessage.Skip(20)],
            HeadersHelper.GetChunkHeaders("1", 2, true, typeof(TestEventOne)));

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        tryCount.ShouldBe(11);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Fact]
    public async Task RetryAndSkipPolicies_ShouldSkip_WhenBatchStillFailingAfterRetries()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(3)
                        .OnError(policy => policy.Retry(10).ThenSkip()))))
            .AddIntegrationSpy()
            .AddDelegateSubscriber<IMessageStreamEnumerable<IIntegrationEvent>>(HandleBatch));

        void HandleBatch(IMessageStreamEnumerable<IIntegrationEvent> batch)
        {
            List<IIntegrationEvent> dummy = [.. batch]; // Enumerate
            tryCount++;
            throw new InvalidOperationException("Retry!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        tryCount.ShouldBe(11);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Fact]
    public async Task RetryAndSkipPolicies_ShouldRetryBatchAndSkipMessage_WhenJsonDeserializationFailsInBatch()
    {
        TestEventOne message = new() { ContentEventOne = "Hello E2E!" };
        byte[] rawMessage = DefaultSerializers.Json.SerializeToBytes(message);
        byte[] invalidRawMessage = "<what?!>"u8.ToArray();
        TestingCollection<List<TestEventOne>> receivedBatches = [];
        int completedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(5)
                        .OnError(policy => policy.Retry(3).ThenSkip()))))
            .AddDelegateSubscriber<IMessageStreamEnumerable<TestEventOne>>(HandleBatch)
            .AddIntegrationSpy());

        async Task HandleBatch(IMessageStreamEnumerable<TestEventOne> batch)
        {
            List<TestEventOne> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne testEvent in batch)
            {
                list.Add(testEvent);
            }

            completedBatches++;
        }

        // Produce 3 valid messages, 1 invalid message, 3 valid messages, 1 invalid message and then 4 valid messages (10 valid messages in total)
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(invalidRawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(invalidRawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedBatches.Count.ShouldBe(8);
        completedBatches.ShouldBe(2);
        receivedBatches[0].Count.ShouldBe(3);
        receivedBatches[1].Count.ShouldBe(3);
        receivedBatches[2].Count.ShouldBe(3);
        receivedBatches[3].Count.ShouldBe(5);
        receivedBatches[4].Count.ShouldBe(1);
        receivedBatches[5].Count.ShouldBe(1);
        receivedBatches[6].Count.ShouldBe(1);
        receivedBatches[7].Count.ShouldBe(5);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(12);
    }

    [Fact]
    public async Task RetryAndSkipPolicies_ShouldRetryBatchAndSkipMessage_WhenJsonDeserializationFailsInBatchOfChunkedMessages()
    {
        TestEventOne message = new() { ContentEventOne = "Hello E2E!" };
        byte[] rawMessage = DefaultSerializers.Json.SerializeToBytes(message);
        byte[] invalidRawMessage = "<what?!>"u8.ToArray();
        TestingCollection<List<TestEventOne>> receivedBatches = [];
        int completedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(5)
                        .OnError(policy => policy.Retry(3).ThenSkip()))))
            .AddDelegateSubscriber<IMessageStreamEnumerable<TestEventOne>>(HandleBatch)
            .AddIntegrationSpy());

        async Task HandleBatch(IMessageStreamEnumerable<TestEventOne> batch)
        {
            List<TestEventOne> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne testEvent in batch)
            {
                list.Add(testEvent);
            }

            completedBatches++;
        }

        // Produce 3 valid messages, 1 invalid message, 3 valid messages, 1 invalid message and then 4 valid messages (10 valid messages in total)
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        for (int i = 0; i < 3; i++)
        {
            await producer.RawProduceAsync(
                [.. rawMessage.Take(10)],
                HeadersHelper.GetChunkHeaders($"{i}", 0, 3));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(10).Take(10)],
                HeadersHelper.GetChunkHeaders($"{i}", 1, 3));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(20)],
                HeadersHelper.GetChunkHeaders($"{i}", 2, 3));
        }

        await producer.RawProduceAsync(invalidRawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(invalidRawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(rawMessage);

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedBatches.Count.ShouldBe(8);
        completedBatches.ShouldBe(2);
        receivedBatches[0].Count.ShouldBe(3);
        receivedBatches[1].Count.ShouldBe(3);
        receivedBatches[2].Count.ShouldBe(3);
        receivedBatches[3].Count.ShouldBe(5);
        receivedBatches[4].Count.ShouldBe(1);
        receivedBatches[5].Count.ShouldBe(1);
        receivedBatches[6].Count.ShouldBe(1);
        receivedBatches[7].Count.ShouldBe(5);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(18);
    }

    // The skipped messages can't be committed while the batch is pending and are consumed again with each retry of the following ones, but they
    // must be skipped right away then
    [Fact]
    public async Task RetryAndSkipPolicies_ShouldRetryEachMessageOnlyOnce_WhenMultipleMessagesFailInBatch()
    {
        byte[] rawMessage = DefaultSerializers.Json.SerializeToBytes(new TestEventOne { ContentEventOne = "Hello E2E!" });
        byte[] invalidRawMessage = "<what?!>"u8.ToArray();
        IRetryErrorPolicyCallback callback = Substitute.For<IRetryErrorPolicyCallback>();
        int receivedMessagesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(2)
                        .OnError(policy => policy.Retry(2).ThenSkip()))))
            .AddSingletonErrorPolicyCallback(callback)
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch) => receivedMessagesCount = await batch.CountAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.RawProduceAsync(rawMessage);
        await producer.RawProduceAsync(invalidRawMessage);
        await producer.RawProduceAsync(invalidRawMessage);
        await producer.RawProduceAsync(invalidRawMessage);
        await producer.RawProduceAsync(rawMessage);

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessagesCount.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
        await callback.Received(6).OnRetryingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());
    }

    // What is skipped while the consumer is stopping isn't committed and is therefore consumed again: its failed attempts start over, or it
    // would be skipped without being retried
    [Theory]
    [InlineData("message")]
    [InlineData("chunked message")]
    [InlineData("batch")]
    public async Task RetryAndSkipPolicies_ShouldRetryAgainAfterRestart_WhenSkippedWhileStopping(string processing)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        byte[] rawMessage = DefaultSerializers.Json.SerializeToBytes(new TestEventOne { ContentEventOne = "Hello E2E!" });
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource skipping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource skipReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback>();
        callback.OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>()).Returns(_ =>
        {
            skipping.TrySetResult();
            return skipReleased.Task;
        });
        int triesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder silverbackBuilder = services
                .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .CommitOffsetEach(1)
                        .Consume<TestEventOne>(ConfigureEndpoint)))
                .AddSingletonErrorPolicyCallback(callback);

            if (processing == "batch")
                silverbackBuilder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync);
            else
                silverbackBuilder.AddDelegateSubscriber<TestEventOne>(HandleMessage);
        });

        void ConfigureEndpoint(KafkaConsumerEndpointConfigurationBuilder<TestEventOne> endpoint)
        {
            endpoint
                .ConsumeFrom(DefaultTopicName)
                .OnError(policy => policy.Retry(1).ThenSkip());

            if (processing == "batch")
                endpoint.EnableBatchProcessing(3);
        }

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch) => HandleMessage(await batch.LastAsync());

        // Two attempts before the stop and two after the restart
        void HandleMessage(TestEventOne message)
        {
            if (Interlocked.Increment(ref triesCount) < 4)
                throw new InvalidOperationException("Failed!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        Type messageType = typeof(TestEventOne);

        if (processing == "batch")
        {
            await producer.RawProduceAsync(rawMessage, HeadersHelper.GetHeaders("1", messageType));
            await producer.RawProduceAsync(rawMessage, HeadersHelper.GetHeaders("2", messageType));
            await producer.RawProduceAsync(rawMessage, HeadersHelper.GetHeaders("3", messageType));
        }
        else if (processing == "chunked message")
        {
            await producer.RawProduceAsync([.. rawMessage.Take(10)], HeadersHelper.GetChunkHeaders("1", 0, 2, messageType));
            await producer.RawProduceAsync([.. rawMessage.Skip(10)], HeadersHelper.GetChunkHeaders("1", 1, 2, messageType));
        }
        else
        {
            await producer.RawProduceAsync(rawMessage, HeadersHelper.GetHeaders("1", messageType));
        }

        await skipping.Task.WaitAsync(timeout);

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);
        Task stopping = consumer.StopAsync().AsTask();
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsWaitingUntilConsumerStops, timeout);
        logEventsCollector.ContainsWaitingUntilConsumerStops().ShouldBeTrue();
        skipReleased.SetResult();
        await stopping.WaitAsync(timeout);

        triesCount.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        await consumer.StartAsync();
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        triesCount.ShouldBe(4);
        await callback.Received(1).OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());
    }
}
