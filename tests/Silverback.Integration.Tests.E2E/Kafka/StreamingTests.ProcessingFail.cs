// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class StreamingTests
{
    [Fact]
    public async Task Streaming_ShouldDisconnect_WhenAsyncEnumerableProcessingFails()
    {
        TestingCollection<TestEventOne> receivedMessages = [];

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
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream));

        async ValueTask HandleUnboundedStream(IAsyncEnumerable<TestEventOne> enumerable)
        {
            await foreach (TestEventOne message in enumerable)
            {
                receivedMessages.Add(message);
                if (receivedMessages.Count == 2)
                    throw new InvalidOperationException("Test");
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count >= 2);

        receivedMessages.Count.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Streaming_ShouldDisconnect_WhenObservableProcessingFails(bool isBehindOperator)
    {
        TestingCollection<TestEventOne> receivedMessages = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .AsObservable()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IMessageStreamObservable<TestEventOne>>(HandleUnboundedStream));

        void HandleUnboundedStream(IMessageStreamObservable<TestEventOne> observable) =>
            (isBehindOperator ? observable.Select(message => message) : observable).Subscribe(message =>
            {
                receivedMessages.Add(message);

                if (receivedMessages.Count == 2)
                    throw new InvalidOperationException("Test");
            });

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count >= 2);

        receivedMessages.Count.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Streaming_ShouldApplyErrorPolicyOnceToFailedMessage_WhenProcessingFails(int failingMessageNumber)
    {
        TestingCollection<TestEventOne> receivedMessages = [];
        StopCallback callback = new();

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
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddSingletonErrorPolicyCallback(callback));

        async ValueTask HandleUnboundedStream(IAsyncEnumerable<TestEventOne> enumerable)
        {
            await foreach (TestEventOne message in enumerable)
            {
                receivedMessages.Add(message);

                if (receivedMessages.Count == failingMessageNumber)
                    throw new InvalidOperationException("Test");
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        receivedMessages.Count.ShouldBe(failingMessageNumber);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(failingMessageNumber - 1);

        IReadOnlyList<(string? Content, Exception Exception)> stoppingCalls = callback.StoppingCalls;
        stoppingCalls.Count.ShouldBe(1);
        stoppingCalls[0].Content.ShouldBe($"{failingMessageNumber}");
        stoppingCalls[0].Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Test");
    }

    [Fact]
    public async Task Streaming_ShouldRollBackFailedMessageAndDisconnect_WhenErrorHandlingFails()
    {
        TestingCollection<TestEventOne> receivedMessages = [];
        TransactionEventsTracker transactionEventsTracker = new();

        // The error handling fails, since the callback invoked when the consumer is stopped throws (the error policies can't be used
        // when streaming)
        IStopConsumerErrorPolicyCallback callback = Substitute.For<IStopConsumerErrorPolicyCallback>();
        callback.OnStoppingConsumerAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>())
            .Returns(Task.FromException(new InvalidOperationException("Callback failed.")));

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
                        .AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddSingletonBrokerBehavior(transactionEventsTracker)
            .AddSingletonErrorPolicyCallback(callback));

        async ValueTask HandleUnboundedStream(IAsyncEnumerable<TestEventOne> enumerable)
        {
            await foreach (TestEventOne message in enumerable)
            {
                receivedMessages.Add(message);

                if (receivedMessages.Count == 2)
                    throw new InvalidOperationException("Test");
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        // The first message is committed by its own pipeline, while the failed one is rolled back, raising the Aborting and Aborted
        // events, as when the error policies don't handle the error
        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() =>
            consumer.Client.Status == ClientStatus.Disconnected && transactionEventsTracker.Events.Contains("Aborted"));

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        receivedMessages.Count.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);
        transactionEventsTracker.Events.Where(transactionEvent => transactionEvent.StartsWith("Abort", StringComparison.Ordinal))
            .ShouldBe(["Aborting", "Aborted"]);
        transactionEventsTracker.Events.Count(transactionEvent => transactionEvent == "Committed").ShouldBe(1);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(TaskCanceledException))] // E.g., an HttpClient timeout, which isn't caused by the consumer stop
    public async Task Streaming_ShouldApplyErrorPolicyOnceToFailedMessage_WhenProcessingFailsWhileOtherSubscriberIsEnumerating(
        Type exceptionType)
    {
        TestingCollection<string?> receivedMessages = [];
        TestingCollection<string?> otherReceivedMessages = [];
        StopCallback callback = new();

        // The other subscriber is registered first: the test fails if the cancellation of its stream, aborted because of the failure, is
        // rethrown instead of the exception of the failed subscriber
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
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventTwo>>(HandleOtherStream)
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleUnboundedStream(IAsyncEnumerable<TestEventOne> stream)
        {
            await foreach (TestEventOne message in stream)
            {
                receivedMessages.Add(message.ContentEventOne);

                if (message.ContentEventOne == "2")
                    throw (Exception)Activator.CreateInstance(exceptionType, "Test")!;
            }
        }

        async Task HandleOtherStream(IAsyncEnumerable<TestEventTwo> stream)
        {
            await foreach (TestEventTwo message in stream)
            {
                otherReceivedMessages.Add(message.ContentEventTwo);
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
            await producer.ProduceAsync(new TestEventTwo { ContentEventTwo = $"{i}" });
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        receivedMessages.ShouldBe(["1", "2"]);
        otherReceivedMessages.ShouldBe(["1"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);

        IReadOnlyList<(string? Content, Exception Exception)> stoppingCalls = callback.StoppingCalls;
        stoppingCalls.Count.ShouldBe(1);
        stoppingCalls[0].Content.ShouldBe("2");
        stoppingCalls[0].Exception.ShouldBeOfType(exceptionType);
        stoppingCalls[0].Exception.Message.ShouldBe("Test");
    }

    [Fact]
    public async Task Streaming_ShouldRollBackWithoutApplyingErrorPolicy_WhenStopCancelsProcessingWhileOtherSubscriberIsEnumerating()
    {
        int processingCount = 0;
        StopCallback callback = new();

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
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventTwo>>(HandleOtherStream)
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleUnboundedStream)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleUnboundedStream(IAsyncEnumerable<TestEventOne> stream, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne dummy in stream)
            {
                Interlocked.Increment(ref processingCount);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        static async Task HandleOtherStream(IAsyncEnumerable<TestEventTwo> stream)
        {
            await foreach (TestEventTwo dummy in stream)
            {
                // Ignore the cancellation token
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventTwo { ContentEventTwo = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await AsyncTestingUtil.WaitAsync(() => processingCount == 1);

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);
        callback.StoppingCalls.ShouldBeEmpty();

        // The message is rolled back and consumed again
        await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await AsyncTestingUtil.WaitAsync(() => processingCount == 2);

        processingCount.ShouldBe(2);
    }

    [Fact]
    public async Task Streaming_ShouldStopWithoutApplyingErrorPolicy_WhenSeveralSubscribersAreWaitingForNextMessage()
    {
        TestingCollection<string?> receivedMessages = [];
        StopCallback callback = new();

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
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventTwo>>(HandleOtherStream)
            .AddSingletonErrorPolicyCallback(callback));

        // Both streams are aborted by the stop, ignoring the cancellation token
        async Task HandleUnboundedStream(IAsyncEnumerable<TestEventOne> stream)
        {
            await foreach (TestEventOne message in stream)
            {
                receivedMessages.Add(message.ContentEventOne);
            }
        }

        async Task HandleOtherStream(IAsyncEnumerable<TestEventTwo> stream)
        {
            await foreach (TestEventTwo message in stream)
            {
                receivedMessages.Add(message.ContentEventTwo);
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventTwo { ContentEventTwo = "2" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        receivedMessages.ShouldBe(["1", "2"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
        callback.StoppingCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Streaming_ShouldApplyErrorPolicyOnceAndDisconnect_WhenConcurrentProcessingFailsWhileNoMessageIsPushed()
    {
        int subscriberCallsCount = 0;
        StopCallback callback = new();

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
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleUnboundedStream(IAsyncEnumerable<TestEventOne> enumerable)
        {
            Interlocked.Increment(ref subscriberCallsCount);

            await Parallel.ForEachAsync(enumerable, new ParallelOptions { MaxDegreeOfParallelism = 2 }, ProcessMessageAsync);
        }

        async ValueTask ProcessMessageAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            if (message.ContentEventOne != "1")
                return;

            // Fail once the second message is committed, while the stream waits for the next message
            await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 2);
            throw new InvalidOperationException("Test");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        subscriberCallsCount.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);

        // The error policies are applied to the message that started the stream, since the failed message isn't known
        IReadOnlyList<(string? Content, Exception Exception)> stoppingCalls = callback.StoppingCalls;
        stoppingCalls.Count.ShouldBe(1);
        stoppingCalls[0].Content.ShouldBe("1");
        stoppingCalls[0].Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Test");
    }

    [Fact]
    public async Task Streaming_ShouldDisconnectWithoutRollingBackCommittedMessage_WhenErrorHandlingFailsWhileNoMessageIsPushed()
    {
        TransactionEventsTracker transactionEventsTracker = new();

        // The error handling fails, since the callback invoked when the consumer is stopped throws
        StopCallback callback = new(() => Task.FromException(new InvalidOperationException("Callback failed.")));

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
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddSingletonBrokerBehavior(transactionEventsTracker)
            .AddSingletonErrorPolicyCallback(callback));

        Task HandleUnboundedStream(IAsyncEnumerable<TestEventOne> enumerable) =>
            Parallel.ForEachAsync(enumerable, new ParallelOptions { MaxDegreeOfParallelism = 2 }, ProcessMessageAsync);

        async ValueTask ProcessMessageAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            if (message.ContentEventOne != "1")
                return;

            // Fail once the second message is committed, while the stream waits for the next message
            await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 2);
            throw new InvalidOperationException("Test");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        // The error handling is applied to the message that started the stream, which was committed by its own pipeline: the consumer is
        // just stopped, without rolling back its transaction again
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
        callback.StoppingCalls.Count.ShouldBe(1);
        transactionEventsTracker.Events.ShouldBe(["Committing", "Committed", "Committing", "Committed"]);
    }

    [Fact]
    public async Task Streaming_ShouldNotStartNewStream_WhenMessageIsConsumedWhileHandlingErrorThrownWhileNoMessageIsPushed()
    {
        LogEventsCollector logEventsCollector = new();
        int subscriberCallsCount = 0;

        // Keep handling the error until the next message stops the consumer, which is disconnected only once the error is handled
        StopCallback callback = new(() => AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping));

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
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleUnboundedStream(IAsyncEnumerable<TestEventOne> enumerable)
        {
            Interlocked.Increment(ref subscriberCallsCount);

            await Parallel.ForEachAsync(enumerable, new ParallelOptions { MaxDegreeOfParallelism = 2 }, ProcessMessageAsync);
        }

        async ValueTask ProcessMessageAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            if (message.ContentEventOne != "1")
                return;

            // Fail once the second message is committed, while the stream waits for the next message
            await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 2);
            throw new InvalidOperationException("Test");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });

        await AsyncTestingUtil.WaitAsync(() => callback.StoppingCalls.Count > 0);
        callback.StoppingCalls.Count.ShouldBe(1);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "3" });

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        consumer.StatusInfo.LatestConsumedMessageIdentifier.ShouldBeOfType<KafkaOffset>().Offset.Value.ShouldBe(2);
        subscriberCallsCount.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
        callback.StoppingCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Streaming_ShouldApplyErrorPolicyOnce_WhenStopAfterErrorThrownWhileNoMessageIsPushedCancelsOtherSubscriber()
    {
        TaskCompletionSource<bool> otherSubscriberWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StopCallback callback = new();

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
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleUnboundedStream)
            .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleMessageAsync)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleUnboundedStream(IAsyncEnumerable<TestEventOne> enumerable) =>
            await Parallel.ForEachAsync(enumerable, new ParallelOptions { MaxDegreeOfParallelism = 2 }, ProcessMessageAsync);

        async ValueTask ProcessMessageAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            if (message.ContentEventOne != "1")
                return;

            // Fail once the second message was pushed and is being handled by the other subscriber
            await otherSubscriberWaiting.Task;
            throw new InvalidOperationException("Test");
        }

        async Task HandleMessageAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            if (message.ContentEventOne != "2")
                return;

            // Canceled by the stop
            otherSubscriberWaiting.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);

        IReadOnlyList<(string? Content, Exception Exception)> stoppingCalls = callback.StoppingCalls;
        stoppingCalls.Count.ShouldBe(1);
        stoppingCalls[0].Content.ShouldBe("1");
        stoppingCalls[0].Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Test");
    }

    private sealed class StopCallback : IStopConsumerErrorPolicyCallback
    {
        private readonly Func<Task>? _onStopping;

        private readonly List<(string? Content, Exception Exception)> _stoppingCalls = [];

        public StopCallback(Func<Task>? onStopping = null)
        {
            _onStopping = onStopping;
        }

        public IReadOnlyList<(string? Content, Exception Exception)> StoppingCalls
        {
            get
            {
                lock (_stoppingCalls)
                {
                    return [.. _stoppingCalls];
                }
            }
        }

        public Task OnStoppingConsumerAsync(IInboundEnvelope envelope, Exception exception)
        {
            lock (_stoppingCalls)
            {
                _stoppingCalls.Add(((envelope.Message as TestEventOne)?.ContentEventOne, exception));
            }

            return _onStopping?.Invoke() ?? Task.CompletedTask;
        }
    }
}
