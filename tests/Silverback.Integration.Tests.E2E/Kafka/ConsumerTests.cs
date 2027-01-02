// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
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
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Tests.Integration.E2E.Util;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class ConsumerTests : KafkaTests
{
    public ConsumerTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task ConnectAsync_ShouldConsumeAndCommit_WhenInitializedHandlerIsPending()
    {
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(
                    "producer",
                    producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(
                    "consumer",
                    consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .DisableAutoCommit()
                        .CommitOffsetEach(1)
                        .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IBrokerClientCollection clients = Host.ServiceProvider.GetRequiredService<IBrokerClientCollection>();
        await clients["producer"].ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        IBrokerClient consumerClient = clients["consumer"];
        consumerClient.Initialized.AddHandler(async _ => await release.Task);

        Task connect = consumerClient.ConnectAsync().AsTask();

        try
        {
            await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 3);

            DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
            Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);
            consumerClient.Status.ShouldBe(ClientStatus.Initialized);
        }
        finally
        {
            release.TrySetResult(true);
        }

        await connect.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ConnectAsync_ShouldStoreOffsets_WhenInitializedHandlerIsPendingAndCommitIsDisabled()
    {
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(5))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(
                    "producer",
                    producer => producer.Produce<TestEventWithKafkaKey>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(
                    "consumer",
                    consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .DisableOffsetsCommit()
                        .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IBrokerClientCollection clients = Host.ServiceProvider.GetRequiredService<IBrokerClientCollection>();
        await clients["producer"].ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 15; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = i });
        }

        IBrokerClient consumerClient = clients["consumer"];
        consumerClient.Initialized.AddHandler(async _ =>
        {
            handlerStarted.SetResult();
            await release.Task;
        });

        Task connect = consumerClient.ConnectAsync().AsTask();

        try
        {
            await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Helper.WaitUntilAllMessagesAreConsumedAsync(TimeSpan.FromSeconds(10));

            Helper.Spy.InboundEnvelopes.Count.ShouldBe(15);
            DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
            consumerClient.Status.ShouldBe(ClientStatus.Initialized);
        }
        finally
        {
            release.TrySetResult(true);
        }

        await connect.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnectClient_WhenProcessingFailsWhileInitializedHandlerIsPending()
    {
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(
                    "producer",
                    producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(
                    "consumer",
                    consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleEvent));

        static void HandleEvent(TestEventOne message) => throw new InvalidOperationException("Processing failed.");

        IBrokerClientCollection clients = Host.ServiceProvider.GetRequiredService<IBrokerClientCollection>();
        await clients["producer"].ConnectAsync();
        await Helper.GetProducerForEndpoint(DefaultTopicName).ProduceAsync(new TestEventOne());

        IBrokerClient consumerClient = clients["consumer"];
        consumerClient.Initialized.AddHandler(async _ => await release.Task);

        Task connect = consumerClient.ConnectAsync().AsTask();

        try
        {
            await AsyncTestingUtil.WaitAsync(() => consumerClient.Status == ClientStatus.Disconnected);

            consumerClient.Status.ShouldBe(ClientStatus.Disconnected);
        }
        finally
        {
            release.TrySetResult(true);
        }

        await connect.WaitAsync(TimeSpan.FromSeconds(10));

        consumerClient.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldStopConsumerAndConsumeAfterRetry_WhenInitializedHandlerFails()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(
                    "producer",
                    producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(
                    "consumer",
                    consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .DisableAutoRecovery()
                        .DisableAutoCommit()
                        .CommitOffsetEach(1)
                        .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IBrokerClientCollection clients = Host.ServiceProvider.GetRequiredService<IBrokerClientCollection>();
        await clients["producer"].ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        int initializedCount = 0;
        consumer.Client.Initialized.AddHandler(_ =>
        {
            if (Interlocked.Increment(ref initializedCount) == 1)
                throw new InvalidOperationException("Handler failed.");

            return ValueTask.CompletedTask;
        });

        await Should.ThrowAsync<InvalidOperationException>(() => consumer.Client.ConnectAsync().AsTask());

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await consumer.Client.ConnectAsync();
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Fact]
    public async Task PauseAndResume_ShouldPauseAndResumeConsuming()
    {
        int[] receivedMessages = [0, 0, 0];
        TopicPartition pausedPartition = new(DefaultTopicName, 1);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<IInboundEnvelope<TestEventWithKafkaKey>>(HandleEnvelope));

        void HandleEnvelope(IInboundEnvelope<TestEventWithKafkaKey> envelope)
        {
            KafkaOffset offset = (KafkaOffset)envelope.BrokerMessageIdentifier;
            receivedMessages[offset.TopicPartition.Partition]++;
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        consumer.Pause([pausedPartition]);

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 1, Content = $"{i}" });
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 2, Content = $"{i}" });
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 3, Content = $"{i}" });
        }

        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Sum() == 6);
        receivedMessages.Sum().ShouldBe(6);
        receivedMessages[pausedPartition.Partition].ShouldBe(0); // First + message ready in queue

        consumer.Resume([pausedPartition]);

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        receivedMessages.Sum().ShouldBe(9);
        receivedMessages[0].ShouldBe(3);
        receivedMessages[1].ShouldBe(3);
        receivedMessages[2].ShouldBe(3);
    }

    [Fact]
    public async Task Seek_ShouldRepositionOffset()
    {
        int[] receivedMessages = [0, 0, 0];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<IInboundEnvelope<TestEventWithKafkaKey>>(HandleEnvelope));

        void HandleEnvelope(IInboundEnvelope<TestEventWithKafkaKey> envelope)
        {
            KafkaOffset offset = (KafkaOffset)envelope.BrokerMessageIdentifier;
            receivedMessages[offset.TopicPartition.Partition]++;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 1, Content = $"{i}" });
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 2, Content = $"{i}" });
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 3, Content = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        receivedMessages.Sum().ShouldBe(9);
        receivedMessages[0].ShouldBe(3);
        receivedMessages[1].ShouldBe(3);
        receivedMessages[2].ShouldBe(3);

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 1, 0));

        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Sum() >= 12);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        receivedMessages.Sum().ShouldBe(12);
        receivedMessages[1].ShouldBe(6);
    }

    [Fact]
    public async Task Seek_ShouldCommitLowerOffsets_WhenSeekingBack()
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableAutoCommit()
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        // The second message is held when consumed again, after seeking back
        async Task HandleMessageAsync(TestEventOne message)
        {
            received.Add(message.ContentEventOne);

            if (message.ContentEventOne == "2" && received.Count > 3)
                await release.Task;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));

        // The records consumed again are committed again, from the offset sought
        await AsyncTestingUtil.WaitAsync(() => received.Count == 5);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 1);
        long committedOffsetsCount = DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName);

        // Released before asserting, so that a failed assertion doesn't hang the consumer stop
        release.SetResult();
        committedOffsetsCount.ShouldBe(1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        received.ShouldBe(["1", "2", "3", "1", "2", "3"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Fact]
    public async Task Seek_ShouldCommitLowerOffsets_WhenSeekingBackWhileProcessing()
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableAutoCommit()
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        // The third message seeks back while being processed, so that it's committed after the seek, and the second message is held when
        // consumed again
        async Task HandleMessageAsync(TestEventOne message)
        {
            received.Add(message.ContentEventOne);

            if (message.ContentEventOne == "3" && received.Count == 3)
            {
                Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single()
                    .Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
            }

            if (message.ContentEventOne == "2" && received.Count > 3)
                await release.Task;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        // The records consumed again are committed again, from the offset sought, although the commit of the third message followed the seek
        await AsyncTestingUtil.WaitAsync(() => received.Count == 5);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 1);
        long committedOffsetsCount = DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName);

        // Released before asserting, so that a failed assertion doesn't hang the consumer stop
        release.SetResult();
        committedOffsetsCount.ShouldBe(1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        received.ShouldBe(["1", "2", "3", "1", "2", "3"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Fact]
    public async Task StopAsync_ShouldCancelProcessing()
    {
        bool received = false;
        bool canceled = false;
        using CancellationTokenSource antiDeadlockCancellationTokenSource = new();
        using SemaphoreSlim semaphore = new(0);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleEventAsync));

        async Task HandleEventAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            received = true;

            while (!cancellationToken.IsCancellationRequested && !antiDeadlockCancellationTokenSource.IsCancellationRequested)
            {
                await Task.Delay(10, CancellationToken.None);
            }

            canceled = true;

            await semaphore.WaitAsync(CancellationToken.None);
        }

        try
        {
            KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

            IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
            await producer.ProduceAsync(new TestEventOne(), cancellationToken: CancellationToken.None);

            await AsyncTestingUtil.WaitAsync(() => received);
            received.ShouldBeTrue();

            consumer.StopAsync().FireAndForget();

            await AsyncTestingUtil.WaitAsync(() => canceled);
            canceled.ShouldBeTrue();
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);

            semaphore.Release();
            await AsyncTestingUtil.WaitAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped);
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        }
        finally
        {
            antiDeadlockCancellationTokenSource.Cancel();
            semaphore.Release(); // in any case, always release to avoid deadlocking
        }
    }

    [Fact]
    public async Task StopAsync_ShouldBlockUntilProcessingFinished()
    {
        bool done = false;
        SemaphoreSlim semaphore = new(0);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleEventAsync));

        async Task HandleEventAsync(TestEventOne message)
        {
            semaphore.Release();
            await Task.Delay(500, CancellationToken.None); // Ignore cancellation
            done = true;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

        await producer.ProduceAsync(new TestEventOne());

        await semaphore.WaitAsync();
        await consumer.StopAsync();
        done.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Theory]
    [InlineData("stop without waiting")]
    [InlineData("disconnect")]
    [InlineData("reconnect")]
    [InlineData("trigger reconnect")]
    [InlineData("poll timeout")]
    public async Task StopAsync_ShouldBlockUntilProcessingFinished_WhenProcessingIsAlreadyCanceled(string cause)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isDone = false;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleEventAsync));

        async Task HandleEventAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            processingStarted.TrySetResult();

            // Ignores the cancellation
            await using CancellationTokenRegistration registration = cancellationToken.Register(() => processingCanceled.TrySetResult());
            await releaseProcessing.Task.WaitAsync(timeout, CancellationToken.None);
            isDone = true;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await producer.ProduceAsync(new TestEventOne());
        await processingStarted.Task.WaitAsync(timeout);

        Task action = cause switch
        {
            "stop without waiting" => consumer.StopAsync(false).AsTask(),
            "disconnect" => consumer.Client.DisconnectAsync().AsTask(),
            "reconnect" => consumer.Client.ReconnectAsync().AsTask(),
            "trigger reconnect" => consumer.TriggerReconnectAsync().AsTask(),
            _ => Task.CompletedTask
        };

        if (cause == "poll timeout")
        {
            new KafkaConsumerLocalTimeoutMonitor().OnConsumerLog(
                new KafkaConsumerLogCallbackContext(
                    new LogMessage(
                        "rdkafka#consumer-1",
                        SyslogLevel.Warning,
                        "MAXPOLL",
                        "[thrd:main]: Application maximum poll interval (10000ms) exceeded by 89ms (adjust max.poll.interval.ms for long-running message processing): leaving group"),
                    consumer));
        }

        await processingCanceled.Task.WaitAsync(timeout);
        Task stopping = consumer.StopAsync().AsTask();

        // Longer than the polling timeout, since the stop waits for the consume loop too
        await Task.Delay(300);
        stopping.IsCompleted.ShouldBeFalse();

        releaseProcessing.SetResult();
        await stopping.WaitAsync(timeout);
        isDone.ShouldBeTrue();
        await action.WaitAsync(timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task StopAsync_ShouldNotWaitForNextStart_WhenAlreadyStopped()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSecond = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<TestEventOne>("first", endpoint => endpoint.ProduceTo(DefaultTopicName, 0))
                    .Produce<TestEventOne>("second", endpoint => endpoint.ProduceTo(DefaultTopicName, 1)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleEventAsync));

        async Task HandleEventAsync(TestEventOne message)
        {
            bool isFirst = message.ContentEventOne == "first";
            (isFirst ? firstStarted : secondStarted).TrySetResult();
            await (isFirst ? releaseFirst : releaseSecond).Task.WaitAsync(timeout);
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await Helper.GetProducerForEndpoint("first").ProduceAsync(new TestEventOne { ContentEventOne = "first" });
        await firstStarted.Task.WaitAsync(timeout);

        await consumer.StopAsync(false);
        Task stopping = consumer.StopAsync().AsTask();
        await consumer.StartAsync();
        await Helper.GetProducerForEndpoint("second").ProduceAsync(new TestEventOne { ContentEventOne = "second" });
        await secondStarted.Task.WaitAsync(timeout);
        stopping.IsCompleted.ShouldBeFalse();

        try
        {
            releaseFirst.SetResult();
            await stopping.WaitAsync(timeout / 2);
        }
        finally
        {
            releaseSecond.SetResult();
        }
    }

    [Fact]
    public async Task StopAsync_ShouldBlockUntilBatchProcessingFinished()
    {
        bool done = false;
        SemaphoreSlim semaphore = new(0);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(3))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleEventAsync));

        async Task HandleEventAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await messages.ToListAsync();
            semaphore.Release();
            await Task.Delay(500, CancellationToken.None); // Ignore cancellation
            done = true;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());

        await semaphore.WaitAsync();
        await consumer.StopAsync();
        done.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task StopAndStart_ShouldConsumeBufferedMessagesAgain()
    {
        TestingCollection<int> receivedMessages = [];
        TaskCompletionSource<bool> firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogEventsCollector logEventsCollector = new();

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
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleEventAsync));

        async Task HandleEventAsync(TestEventOne message)
        {
            int value = int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture);
            receivedMessages.Add(value);

            if (value != 0)
                return;

            firstStarted.TrySetResult(true);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        try
        {
            for (int i = 0; i < 5; i++)
            {
                await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
            }

            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // The other messages are fetched and buffered while the first one is being processed
            await AsyncTestingUtil.WaitAsync(() =>
                logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[0]@4"));
            logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[0]@4").ShouldBeTrue();

            Task stop = consumer.StopAsync().AsTask();
            release.TrySetResult(true);
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult(true);
        }

        await consumer.StartAsync();
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "5" });

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe([0, 1, 2, 3, 4, 5]);
        DefaultConsumerGroup.GetCommittedOffset(new TopicPartition(DefaultTopicName, 0))!.Offset.Value.ShouldBe(6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldProduceReturnedMessagesAndCommit_WhenStoppedWhileProcessing(bool asyncEnumerable)
    {
        int invocationsCount = 0;
        TaskCompletionSource<bool> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddProducer(producer => producer
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("output")))
                    .AddConsumer(consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .CommitOffsetEach(1)
                        .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))));

            if (asyncEnumerable)
                builder.AddDelegateSubscriber<TestEventOne, CancellationToken, IAsyncEnumerable<TestEventTwo>>(HandleAsync);
            else
                builder.AddDelegateSubscriber<TestEventOne, CancellationToken, IEnumerable<TestEventTwo>>(Handle);
        });

        IEnumerable<TestEventTwo> Handle(TestEventOne message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref invocationsCount);
            processingStarted.TrySetResult(true);
            cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));

            return Enumerable.Range(1, 3)
                .Select(i => new TestEventTwo { ContentEventTwo = i.ToString(CultureInfo.InvariantCulture) });
        }

        IAsyncEnumerable<TestEventTwo> HandleAsync(TestEventOne message, CancellationToken cancellationToken) =>
            Handle(message, cancellationToken).ToAsyncEnumerable();

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

        await Helper.GetProducerForEndpoint(DefaultTopicName).ProduceAsync(new TestEventOne());
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        invocationsCount.ShouldBe(1);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);
        Helper.GetTopic("output").GetAllMessages().GetContentAsString().ShouldBe(
            new[] { 1, 2, 3 }.Select(number => $"{{\"ContentEventTwo\":\"{number}\"}}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAndStart_ShouldConsumeEveryMessage_WhenRebalanceOccursWhileStopped(bool waitForRevocation)
    {
        TestingCollection<int> receivedMessages = [];
        TaskCompletionSource<bool> firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogEventsCollector logEventsCollector = new();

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
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleEventAsync));

        async Task HandleEventAsync(TestEventOne message)
        {
            int value = int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture);
            receivedMessages.Add(value);

            if (value != 0)
                return;

            firstStarted.TrySetResult(true);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        try
        {
            for (int i = 0; i < 5; i++)
            {
                await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
            }

            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await AsyncTestingUtil.WaitAsync(() =>
                logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[0]@4"));
            logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[0]@4").ShouldBeTrue();

            Task stop = consumer.StopAsync().AsTask();
            release.TrySetResult(true);
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult(true);
        }

        // The restart seeks back to the first uncommitted message, unless the partition is revoked first: the reassignment then
        // resumes from the committed offset
        DefaultConsumerGroup.Rebalance();

        if (waitForRevocation)
        {
            await AsyncTestingUtil.WaitAsync(() =>
                logEventsCollector.Contains(KafkaLogEvents.PartitionRevoked.EventId, $"{DefaultTopicName}[0]"));
            logEventsCollector.Contains(KafkaLogEvents.PartitionRevoked.EventId, $"{DefaultTopicName}[0]").ShouldBeTrue();
        }

        await consumer.StartAsync();
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "5" });

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.Distinct().Order().ShouldBe([0, 1, 2, 3, 4, 5]);
        DefaultConsumerGroup.GetCommittedOffset(new TopicPartition(DefaultTopicName, 0))!.Offset.Value.ShouldBe(6);
    }

    [Fact]
    public async Task StopAndStart_ShouldConsumeBufferedMessagesAgain_WhenProcessingAllPartitionsTogether()
    {
        ConcurrentDictionary<int, TestingCollection<int>> receivedMessages = new();
        int receivedCount = 0;
        TaskCompletionSource<bool> firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogEventsCollector logEventsCollector = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .ProcessAllPartitionsTogether()
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<IInboundEnvelope<TestEventWithKafkaKey>>(HandleEnvelopeAsync));

        async Task HandleEnvelopeAsync(IInboundEnvelope<TestEventWithKafkaKey> envelope)
        {
            KafkaOffset offset = (KafkaOffset)envelope.BrokerMessageIdentifier;
            receivedMessages
                .GetOrAdd(offset.TopicPartition.Partition.Value, _ => [])
                .Add(int.Parse(envelope.Message!.Content!, CultureInfo.InvariantCulture));

            if (Interlocked.Increment(ref receivedCount) != 1)
                return;

            firstStarted.TrySetResult(true);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        try
        {
            // The keys 1, 2 and 3 are routed to different partitions
            for (int i = 0; i < 5; i++)
            {
                await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 1, Content = i.ToString(CultureInfo.InvariantCulture) });
                await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 2, Content = i.ToString(CultureInfo.InvariantCulture) });
                await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 3, Content = i.ToString(CultureInfo.InvariantCulture) });
            }

            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // The other messages are fetched and buffered while the first one is being processed
            await AsyncTestingUtil.WaitAsync(() => Enumerable.Range(0, 3).All(partition =>
                logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[{partition}]@4")));

            for (int partition = 0; partition < 3; partition++)
            {
                logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[{partition}]@4").ShouldBeTrue();
            }

            Task stop = consumer.StopAsync().AsTask();
            release.TrySetResult(true);
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult(true);
        }

        await consumer.StartAsync();
        await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 1, Content = "5" });
        await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 2, Content = "5" });
        await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 3, Content = "5" });

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.Keys.Order().ShouldBe([0, 1, 2]);

        for (int partition = 0; partition < 3; partition++)
        {
            receivedMessages[partition].ShouldBe([0, 1, 2, 3, 4, 5]);
            DefaultConsumerGroup.GetCommittedOffset(new TopicPartition(DefaultTopicName, partition))!.Offset.Value.ShouldBe(6);
        }
    }
}
