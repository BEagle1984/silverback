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
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class ErrorPoliciesTests
{
    [Theory]
    [InlineData("skip")]
    [InlineData("stop")]
    [InlineData("retry")]
    public async Task ErrorPolicy_ShouldNotBeApplied_WhenStopCancelsProcessing(string policy)
    {
        int tryCount = 0;
        TaskCompletionSource<bool> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISkipMessageErrorPolicyCallback callback =
            Substitute.For<ISkipMessageErrorPolicyCallback, IRetryErrorPolicyCallback, IStopConsumerErrorPolicyCallback>();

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
                        .OnError(errorPolicy => ConfigureErrorPolicy(errorPolicy, policy)))))
            .AddDelegateSubscriber<IIntegrationEvent, CancellationToken>(HandleMessageAsync)
            .AddSingletonErrorPolicyCallback(callback)
            .AddIntegrationSpy());

        async Task HandleMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref tryCount) > 1)
                return;

            processingStarted.TrySetResult(true);

            // The first attempt is canceled by the stop
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The blocking stop waits for the canceled processing
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        callback.ReceivedCalls().ShouldBeEmpty();
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);

        await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Helper.WaitUntilAllMessagesAreConsumedAsync(TimeSpan.FromSeconds(10));

        // Processed again and acknowledged once
        tryCount.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
        Helper.Spy.InboundEnvelopes[1].Headers.Contains(DefaultMessageHeaders.FailedAttempts).ShouldBeFalse();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
        callback.ReceivedCalls().ShouldBeEmpty();
    }

    // The message is skipped while the consumer is stopping, so it's consumed again: as many times as when it was consumed the first time,
    // since the previous attempts are reset before that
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
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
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
        failuresCount.ShouldBe(2);
        released.SetResult();
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        failuresCount.ShouldBe(4);
        processedCount.ShouldBe(1);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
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
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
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
        await Helper.WaitUntilAllMessagesAreConsumedAsync(TimeSpan.FromSeconds(10));

        tryCount.ShouldBe(2);
        disconnectingCount.ShouldBe(0);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task CustomPolicy_ShouldNotLoseFailedMessage_WhenTriggeringReconnect()
    {
        ConcurrentQueue<string?> received = new();
        TaskCompletionSource allMessagesDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int deliveredCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .LimitBackpressure(5)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .OnError(new ReconnectErrorPolicy()))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        async Task HandleMessage(TestEventOne message)
        {
            received.Enqueue(message.ContentEventOne);

            if (message.ContentEventOne == "2" && received.Count(content => content == "2") == 1)
            {
                // A message still being delivered when the client disconnects might be processed before the ones delivered again
                await allMessagesDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Test");
            }
        }

        // Invoked after the handler of the consumer, which wrote the message to its channel already
        IMqttClientWrapper client = (IMqttClientWrapper)Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single().Client;
        client.MessageReceived.AddHandler(_ =>
        {
            if (Interlocked.Increment(ref deliveredCount) == 5)
                allMessagesDelivered.TrySetResult();

            return ValueTask.CompletedTask;
        });

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        // Neither the failed message nor the following ones are processed until the client reconnects, which delivers them again
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 6, TimeSpan.FromSeconds(10));
        await Helper.WaitUntilAllMessagesAreConsumedAsync(TimeSpan.FromSeconds(10));

        received.ShouldBe(["1", "2", "2", "3", "4", "5"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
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
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(10, TimeSpan.FromMilliseconds(200))
                        .OnError(policy => policy
                            .Retry(retry => retry
                                .ApplyTo<InvalidOperationException>()
                                .WithInterval(TimeSpan.FromSeconds(2)))))))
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

        // The reading is stopped in the background after the rollback, during the delay of the retry, and isn't started again until the
        // message is processed
        batchReleased.SetResult();
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryProcessing, timeout);
        logEventsCollector.ContainsRetryProcessing().ShouldBeTrue();
        canceledMessageBehavior.Cancel();

        await AsyncTestingUtil.WaitAsync(() => processedMessages.Count == 2, timeout);
        processedMessages.ShouldBe(["Message 1", "Message 2"]);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        logEventsCollector.Count(IntegrationLogEvents.ProcessingConsumedMessageError.EventId).ShouldBe(0);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeFalse();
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
