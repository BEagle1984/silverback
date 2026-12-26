// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class BatchProcessingTests
{
    // The subscriber received only a part of the batch, whatever happens before it returns
    [Fact]
    public async Task Batch_ShouldNotBeAcknowledged_WhenMaxWaitTimeElapsesWhileSubscriberReturnsBecauseOfStop()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TimeSpan maxWaitTime = TimeSpan.FromMinutes(1);
        FakeTimeProvider timeProvider = new();
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource messageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int batchesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSingleton<TimeProvider>(timeProvider)
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(10, maxWaitTime)))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            int batchNumber = Interlocked.Increment(ref batchesCount);

            await foreach (TestEventOne message in batch)
            {
                if (message.ContentEventOne != "2")
                    continue;

                messageReceived.TrySetResult();

                if (batchNumber == 1)
                    await released.Task.WaitAsync(TimeSpan.FromSeconds(30));

                return;
            }
        }

        bool IsMaxWaitTimeEnforced() =>
            logEventsCollector.ContainsSequenceCompleting("BatchSequence") ||
            logEventsCollector.Contains(IntegrationLogEvents.Tracing.EventId, "Aborting BatchSequence ");

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        try
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
            await messageReceived.Task.WaitAsync(timeout);

            Task stopping = consumer.StopAsync().AsTask();
            await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping, timeout);
            logEventsCollector.ContainsChannelStopping().ShouldBeTrue();
            IsMaxWaitTimeEnforced().ShouldBeFalse();

            timeProvider.Advance(maxWaitTime);
            await AsyncTestingUtil.WaitAsync(IsMaxWaitTimeEnforced, timeout);
            IsMaxWaitTimeEnforced().ShouldBeTrue();
            released.SetResult();
            await stopping.WaitAsync(timeout);
        }
        finally
        {
            released.TrySetResult();
        }

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await consumer.StartAsync().AsTask().WaitAsync(timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        batchesCount.ShouldBe(2);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    // The batch is closed by its max wait time and still being processed when the next message is rolled back to be retried
    [Fact]
    public async Task Batch_ShouldBeConsumedAgain_WhenItsRollbackFailsWhileFollowingMessageIsRolledBack()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource batchReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource batchReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<string?> processedMessages = [];
        int batchesCount = 0;
        int failuresCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(10, TimeSpan.FromMilliseconds(300))
                        .OnError(policy => policy.Retry(1).ThenSkip())))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, ISilverbackContext>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 1,
                    async (context, next, cancellationToken) =>
                    {
                        // Only the message published once the first batch is ready
                        if (batchReady.Task.IsCompleted && Interlocked.Increment(ref failuresCount) == 1)
                            throw new InvalidOperationException("Retry!");

                        await next(context, cancellationToken);
                    })));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, ISilverbackContext context)
        {
            List<string?> batchMessages = [];

            await foreach (TestEventOne message in batch)
            {
                batchMessages.Add(message.ContentEventOne);
            }

            if (Interlocked.Increment(ref batchesCount) > 1)
            {
                batchMessages.ForEach(processedMessages.Add);
                return;
            }

            context.GetConsumerPipelineContext().TransactionManager.Aborting.AddHandler(_ =>
                throw new InvalidOperationException("Rollback failed."));

            batchReady.SetResult();
            await batchReleased.Task.WaitAsync(TimeSpan.FromSeconds(30));

            throw new OperationCanceledException("Canceled.");
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
        await batchReady.Task.WaitAsync(timeout);
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping, timeout);
        logEventsCollector.ContainsChannelStopping().ShouldBeTrue();
        batchReleased.SetResult();

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await AsyncTestingUtil.WaitAsync(() => processedMessages.Count >= 3, timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        processedMessages.ShouldBe(["1", "2", "3"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }
}
