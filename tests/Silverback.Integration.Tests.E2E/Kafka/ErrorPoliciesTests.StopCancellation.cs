// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers.Subscriptions;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ErrorPoliciesTests
{
    [Theory]
    [InlineData("skip")]
    [InlineData("retry")]
    public async Task ErrorPolicy_ShouldLeaveConsumerStopped_WhenRollbackFailsWhileStopping(string policy)
    {
        TaskCompletionSource<bool> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> rollbackFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(errorPolicy => ConfigureErrorPolicy(errorPolicy, policy)))))
            .AddDelegateSubscriber<IIntegrationEvent, ISilverbackContext, CancellationToken>(HandleMessageAsync));

        async Task HandleMessageAsync(IIntegrationEvent message, ISilverbackContext context, CancellationToken cancellationToken)
        {
            // The failed rollback makes the error policy reconnect the consumer
            context.GetConsumerPipelineContext().TransactionManager.Aborting.AddHandler(_ =>
            {
                rollbackFailed.TrySetResult(true);
                throw new InvalidOperationException("Rollback failed.");
            });

            processingStarted.TrySetResult(true);

            try
            {
                // Canceled by the stop
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Not a cancellation, for the error policy to be applied
                throw new InvalidOperationException("Processing failed.");
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The blocking stop waits for the processing requesting the reconnect. A deadlock makes this wait time out but also hangs the
        // host disposal, which stops the same consumer, so the run then only ends through the blame hang timeout.
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        rollbackFailed.Task.IsCompleted.ShouldBeTrue();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("stop")]
    [InlineData("retry")]
    public async Task ErrorPolicy_ShouldNotBeApplied_WhenStopCancelsProcessing(string policy)
    {
        TaskCompletionSource<bool> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISkipMessageErrorPolicyCallback callback =
            Substitute.For<ISkipMessageErrorPolicyCallback, IRetryErrorPolicyCallback, IStopConsumerErrorPolicyCallback>();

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
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(errorPolicy => ConfigureErrorPolicy(errorPolicy, policy)))))
            .AddDelegateSubscriber<IIntegrationEvent, CancellationToken>(HandleMessageAsync)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            processingStarted.TrySetResult(true);

            // Canceled by the stop
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The blocking stop waits for the canceled processing
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        consumer.StatusInfo.Status.ShouldNotBe(ConsumerStatus.Stopped);
    }

    // The exceptions of the asynchronous handlers and of the subscribers invoked in parallel are wrapped in an AggregateException
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopPolicy_ShouldNotBeApplied_WhenStopCancelsParallelSubscribersOrAsynchronousHandler(bool isHandlerCanceled)
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IStopConsumerErrorPolicyCallback callback = Substitute.For<IStopConsumerErrorPolicyCallback>();
        DelegateSubscriptionOptions parallelSubscriptionOptions = new() { IsExclusive = false };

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
                        .OnError(errorPolicy => errorPolicy.Stop()))))
            .AddDelegateSubscriber<TestEventOne, ISilverbackContext, CancellationToken>(HandleMessageAsync, parallelSubscriptionOptions)
            .AddDelegateSubscriber<TestEventOne, ISilverbackContext, CancellationToken>(HandleMessageAsync, parallelSubscriptionOptions)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleMessageAsync(TestEventOne message, ISilverbackContext context, CancellationToken cancellationToken)
        {
            if (isHandlerCanceled)
            {
                context.GetConsumerPipelineContext().TransactionManager.Committing
                    .AddHandler(async _ => await WaitUntilCanceledAsync(cancellationToken));
            }
            else
            {
                await WaitUntilCanceledAsync(cancellationToken);
            }
        }

        async Task WaitUntilCanceledAsync(CancellationToken cancellationToken)
        {
            processingStarted.TrySetResult();

            // Canceled by the stop
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The blocking stop waits for the canceled processing
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task StopPolicy_ShouldNotBeApplied_WhenStopCancelsStreamProcessing()
    {
        TaskCompletionSource<bool> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IStopConsumerErrorPolicyCallback callback = Substitute.For<IStopConsumerErrorPolicyCallback>();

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
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .AllowStreaming()
                        .OnError(errorPolicy => errorPolicy.Stop()))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleStreamAsync)
            .AddSingletonErrorPolicyCallback(callback));

        async Task HandleStreamAsync(IAsyncEnumerable<TestEventOne> stream, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne dummy in stream)
            {
                processingStarted.TrySetResult(true);

                // Canceled by the stop
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The blocking stop waits for the canceled processing
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        consumer.StatusInfo.Status.ShouldNotBe(ConsumerStatus.Stopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopPolicy_ShouldStopAndDisconnect_WhenStreamSubscriberThrowsOperationCanceledExceptionNotCausedByStop(bool allowStreaming)
    {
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
                    .Consume<TestEventOne>(endpoint =>
                    {
                        endpoint.ConsumeFrom(DefaultTopicName).OnError(policy => policy.Stop());

                        if (allowStreaming)
                            endpoint.AllowStreaming();
                        else
                            endpoint.EnableBatchProcessing(5);
                    })))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleStreamAsync));

        static async Task HandleStreamAsync(IAsyncEnumerable<TestEventOne> stream)
        {
            await foreach (TestEventOne dummy in stream)
            {
                // Not caused by the stop (e.g. a timed out HTTP request): the error policies must be applied, even though the stop they
                // cause cancels the token (when batching, before the exception reaches the transaction handler)
                throw new TaskCanceledException("Unrelated timeout");
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });

        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected, TimeSpan.FromSeconds(10));

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopPolicy_ShouldNotStopNorDisconnect_WhenMessageFailsAfterConsumerWasStopped(bool isRestartedBeforeFailure)
    {
        int tryCount = 0;
        int disconnectingCount = 0;
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessageAsync));

        // The first attempt ignores the cancellation and fails only once the consumer was stopped
        async Task HandleMessageAsync(IIntegrationEvent message)
        {
            if (Interlocked.Increment(ref tryCount) > 1)
                return;

            processingStarted.TrySetResult();
            await failProcessing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException("Test");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        consumer.Client.Disconnecting.AddHandler(_ =>
        {
            Interlocked.Increment(ref disconnectingCount);
            return ValueTask.CompletedTask;
        });

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (isRestartedBeforeFailure)
        {
            await consumer.StopAsync(false).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            failProcessing.TrySetResult();
        }
        else
        {
            Task stopping = consumer.StopAsync().AsTask();
            failProcessing.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));

            // The client would be disconnected right after the failure
            await Task.Delay(100);
            consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
            disconnectingCount.ShouldBe(0);

            await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }

        await AsyncTestingUtil.WaitAsync(() => tryCount > 1, TimeSpan.FromSeconds(10));
        await Helper.WaitUntilAllMessagesAreCommittedAsync(TimeSpan.FromSeconds(10));

        tryCount.ShouldBe(2);
        disconnectingCount.ShouldBe(0);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);
    }

    [Fact]
    public async Task CustomPolicy_ShouldNotLoseFailedMessage_WhenTriggeringReconnect()
    {
        ConcurrentQueue<string?> received = new();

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
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(new ReconnectErrorPolicy()))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        void HandleMessage(TestEventOne message)
        {
            received.Enqueue(message.ContentEventOne);

            if (message.ContentEventOne == "2" && received.Count(content => content == "2") == 1)
                throw new InvalidOperationException("Test");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        // Neither the failed message nor the following ones are processed until the client reconnects, which delivers them again
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 6, TimeSpan.FromSeconds(10));
        await Helper.WaitUntilAllMessagesAreCommittedAsync(TimeSpan.FromSeconds(10));

        received.ShouldBe(["1", "2", "2", "3", "4", "5"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    [Fact]
    public async Task StopPolicy_ShouldNotProcessMessagesWaitingForOtherPartitions_WhenParallelismIsLimited()
    {
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string?> processedMessages = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(5)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .LimitParallelism(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Stop()))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message)
        {
            processedMessages.Enqueue(message.ContentEventOne);
            await releaseProcessing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException("Processing failed.");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        for (int partition = 0; partition < 5; partition++)
        {
            int currentPartition = partition;
            IProducer producer = Helper.GetProducer(producer => producer
                .WithBootstrapServers("PLAINTEXT://e2e")
                .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, currentPartition)));
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{partition}" });
        }

        // Let the other partitions read their message and wait for their turn
        await AsyncTestingUtil.WaitAsync(() => !processedMessages.IsEmpty);
        await Task.Delay(100);
        releaseProcessing.SetResult();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        processedMessages.Count.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
    }

    // The failed batch is rolled back to be retried while the following message is being processed: both are consumed again, whatever the
    // exception that the message is canceled with
    [Fact]
    public async Task ErrorPolicy_ShouldNotBeApplied_WhenProcessingIsCanceledWhilePreviousBatchIsRolledBack()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        CanceledMessageConsumerBehavior canceledMessageBehavior = new();
        TaskCompletionSource batchReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource batchReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string?> processedMessages = new();
        int batchesCount = 0;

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
                        .OnError(policy => policy
                            .Retry(retry => retry
                                .ApplyTo<InvalidOperationException>()
                                .WithInterval(TimeSpan.FromMilliseconds(500)))))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(canceledMessageBehavior));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> messages = [];

            await foreach (TestEventOne message in batch)
            {
                messages.Add(message.ContentEventOne);
            }

            if (Interlocked.Increment(ref batchesCount) == 1)
            {
                batchReceived.TrySetResult();
                await batchReleased.Task.WaitAsync(TimeSpan.FromSeconds(20));

                throw new InvalidOperationException("Retry!");
            }

            messages.ForEach(processedMessages.Enqueue);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 1" });
        await batchReceived.Task.WaitAsync(timeout);
        await producer.ProduceAsync(
            new TestEventOne { ContentEventOne = "Message 2" },
            [new MessageHeader(CanceledMessageConsumerBehavior.HeaderName, "true")]);
        await canceledMessageBehavior.Received.WaitAsync(timeout);

        // The rollback stops the reading before the delay of the retry, and the reading isn't started again until the message is processed
        batchReleased.SetResult();
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryProcessing, timeout);
        logEventsCollector.ContainsRetryProcessing().ShouldBeTrue();
        canceledMessageBehavior.Cancel();

        await AsyncTestingUtil.WaitAsync(() => processedMessages.Count == 2, timeout);
        processedMessages.ShouldBe(["Message 1", "Message 2"]);
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        logEventsCollector.Count(IntegrationLogEvents.ProcessingConsumedMessageError.EventId).ShouldBe(0);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeFalse();
    }

    // The message is skipped while the consumer is stopping, so it isn't committed but consumed again: as many times as when it was consumed
    // the first time, since the previous attempts are reset before that
    [Fact]
    public async Task SkipPolicy_ShouldRetryAsManyTimesAsConfigured_WhenConsumerIsRestartedWhileSkipping()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TaskCompletionSource skipping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int failuresCount = 0;
        int processedCount = 0;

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
                        .OnError(policy => policy.Retry(1).ThenSkip()))))
            .AddDelegateSubscriber<TestEventOne, ISilverbackContext>(HandleMessage));

        void HandleMessage(TestEventOne message, ISilverbackContext context)
        {
            if (message.ContentEventOne != "Fail")
            {
                Interlocked.Increment(ref processedCount);
                return;
            }

            if (Interlocked.Increment(ref failuresCount) == 2)
            {
                context.GetConsumerPipelineContext().TransactionManager.Aborting.AddHandler(async _ =>
                {
                    skipping.TrySetResult();
                    await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
                });
            }

            throw new InvalidOperationException("Processing failed.");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Fail" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Next" });
        await skipping.Task.WaitAsync(timeout);

        await consumer.StopAsync(false).AsTask().WaitAsync(timeout);
        await consumer.StartAsync().AsTask().WaitAsync(timeout);

        // Leave the time to consume the message again
        await AsyncTestingUtil.WaitAsync(() => failuresCount > 2, TimeSpan.FromMilliseconds(300));
        released.SetResult();
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        failuresCount.ShouldBe(4);
        processedCount.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
    }

    private static void ConfigureErrorPolicy(IErrorPolicyBuilder errorPolicy, string policy)
    {
        switch (policy)
        {
            case "skip":
                errorPolicy.Skip();
                break;
            case "stop":
                errorPolicy.Stop();
                break;
            case "move":
                errorPolicy.MoveTo(MoveTargetTopicName);
                break;
            default:
                errorPolicy.Retry(10);
                break;
        }
    }

    private sealed class ReconnectErrorPolicy : IErrorPolicy, IErrorPolicyImplementation
    {
        public IErrorPolicyImplementation Build(IServiceProvider serviceProvider) => this;

        public bool CanHandle(ConsumerPipelineContext context, Exception exception) => true;

        public async Task<bool> HandleErrorAsync(ConsumerPipelineContext context, Exception exception)
        {
            await context.Consumer.TriggerReconnectAsync();

            return true;
        }
    }

    // Holds the marked message and then cancels its first processing, before it's added to a sequence
    private sealed class CanceledMessageConsumerBehavior : IConsumerBehavior
    {
        public const string HeaderName = "x-test-cancel";

        private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Received => _received.Task;

        public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 1;

        public void Cancel() => _canceled.TrySetResult();

        public async ValueTask HandleAsync(
            ConsumerPipelineContext context,
            ConsumerBehaviorHandler next,
            CancellationToken cancellationToken)
        {
            if (context.Envelope.Headers.Contains(HeaderName) && _received.TrySetResult())
            {
                await _canceled.Task.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);

                throw new TaskCanceledException("Canceled.");
            }

            await next(context, cancellationToken);
        }
    }
}
