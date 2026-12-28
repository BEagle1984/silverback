// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class BatchProcessingTests
{
    [Fact]
    public async Task Batch_ShouldReplayBatchFromFirstMessage_WhenConsumerIsStoppedAndRestarted()
    {
        TestingCollection<List<string?>> receivedBatches = [];
        TaskCompletionSource<bool> secondMessageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in batch)
            {
                list.Add(message.ContentEventOne);

                if (list.Count == 2)
                    secondMessageReceived.TrySetResult(true);
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await secondMessageReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedBatches.Count.ShouldBe(2);
        receivedBatches[0].ShouldBe(["1", "2"]);
        receivedBatches[1].ShouldBe(["1", "2", "3"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_ShouldBeConsumedAgain_WhenSubscriberReturnsBecauseConsumerIsStopping(bool isReconnecting)
    {
        // The batch can be aborted by the stopped reader before the subscriber returns. The opposite order is covered by SequenceBaseTests.
        TestingCollection<List<string?>> completedBatches = [];
        int secondMessageReceivedCount = 0;
        LogEventsCollector logEventsCollector = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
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
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5))))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            List<string?> list = [];

            try
            {
                await foreach (TestEventOne message in batch.WithCancellation(cancellationToken))
                {
                    list.Add(message.ContentEventOne);

                    if (list.Count == 2)
                        Interlocked.Increment(ref secondMessageReceivedCount);
                }

                completedBatches.Add(list);
            }
            catch (OperationCanceledException)
            {
                // Returns normally, expecting the incomplete batch to be consumed again
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(() => secondMessageReceivedCount == 1, TimeSpan.FromSeconds(10));
        secondMessageReceivedCount.ShouldBe(1);

        if (isReconnecting)
        {
            await consumer.TriggerReconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

            // Not to publish while reconnecting: the mocked client can still deliver the message through the closed connection, and it would
            // be consumed before the ones delivered again
            await AsyncTestingUtil.WaitAsync(() => secondMessageReceivedCount == 2, TimeSpan.FromSeconds(10));
            secondMessageReceivedCount.ShouldBe(2);
        }
        else
        {
            await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

            // The stop doesn't wait for the rollback of the batch, which would replay its messages again if it ended after the restart
            await AsyncTestingUtil.WaitAsync(
                () => logEventsCollector.ContainsSequenceAborted("BatchSequence batch-"),
                TimeSpan.FromSeconds(10));
            logEventsCollector.ContainsSequenceAborted("BatchSequence batch-").ShouldBeTrue();

            await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await AsyncTestingUtil.WaitAsync(() => completedBatches.Count >= 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        completedBatches.Count.ShouldBe(1);
        completedBatches[0].ShouldBe(["1", "2", "3"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("stop by subscriber")]
    [InlineData("reconnect by subscriber")]
    public async Task Batch_ShouldBeAcknowledgedOnce_WhenSubscriberProcessesLastMessageDespiteStop(string scenario)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TaskCompletionSource lastMessageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<List<string?>> batches = [];
        TestingCollection<List<string?>> completedBatches = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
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
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5))))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IAsyncEnumerable<IInboundEnvelope<TestEventOne>>, CancellationToken>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<IInboundEnvelope<TestEventOne>> batch, CancellationToken cancellationToken)
        {
            List<string?> list = [];
            batches.Add(list);

            // The cancellation doesn't interrupt the enumeration, since the token isn't passed to it
            await foreach (IInboundEnvelope<TestEventOne> envelope in batch)
            {
                list.Add(envelope.Message?.ContentEventOne);

                if (envelope.Message?.ContentEventOne != "3")
                    continue;

                if (scenario == "stop by subscriber")
                    await envelope.Consumer.StopAsync();
                else if (scenario == "reconnect by subscriber")
                    await envelope.Consumer.TriggerReconnectAsync();

                lastMessageReceived.TrySetResult();
                await Task.Delay(timeout, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                cancellationToken.IsCancellationRequested.ShouldBeTrue();
            }

            completedBatches.Add(list);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await ProduceAsync(1, 3);
        await lastMessageReceived.Task.WaitAsync(timeout);

        if (scenario == "stop")
            await consumer.StopAsync().AsTask().WaitAsync(timeout);

        await AsyncTestingUtil.WaitAsync(() => completedBatches.Count == 1, timeout);

        if (scenario != "reconnect by subscriber")
        {
            await AsyncTestingUtil.WaitAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped, timeout);
            await consumer.StopAsync().AsTask().WaitAsync(timeout);
            DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
            await consumer.StartAsync().AsTask().WaitAsync(timeout);
        }

        await ProduceAsync(4, 6);
        await AsyncTestingUtil.WaitAsync(() => completedBatches.Count == 2, timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        batches.Count.ShouldBe(2);
        completedBatches.Count.ShouldBe(2);
        completedBatches[0].ShouldBe(["1", "2", "3"]);
        completedBatches[1].ShouldBe(["4", "5", "6"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);

        async Task ProduceAsync(int from, int to)
        {
            for (int i = from; i <= to; i++)
            {
                await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
            }
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("reconnect")]
    [InlineData("connection lost")]
    public async Task Batch_ShouldBeConsumedAgainOnlyOnceSubscriberReturns_WhenSubscriberIgnoresCancellation(string scenario)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<List<string?>> completedBatches = [];
        int enumeratedCount = 0;
        int batchesCount = 0;
        int activeBatchesCount = 0;
        int overlappingBatchesCount = 0;
        int connectionsCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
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
                        .EnableBatchProcessing(5, TimeSpan.FromMinutes(5))))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .Services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>());

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> list = [];
            Interlocked.Increment(ref batchesCount);

            if (Interlocked.Increment(ref activeBatchesCount) > 1)
                Interlocked.Increment(ref overlappingBatchesCount);

            try
            {
                await foreach (TestEventOne message in batch)
                {
                    list.Add(message.ContentEventOne);
                    Interlocked.Increment(ref enumeratedCount);
                }

                completedBatches.Add(list);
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

        MqttConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<MqttConsumer>().Single();
        consumer.Client.Connected.AddHandler(_ =>
        {
            Interlocked.Increment(ref connectionsCount);
            return ValueTask.CompletedTask;
        });
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await PublishAsync(1, 2, 3);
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
                ((RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>())
                    .LoseConnection(DefaultClientId);
                break;
        }

        await canceled.Task.WaitAsync(timeout);

        // Kept by the session, if the client is disconnected
        if (scenario != "reconnect")
            await PublishAsync(4, 5);

        // Leave the time to consume the messages again
        await AsyncTestingUtil.WaitAsync(() => batchesCount > 1, TimeSpan.FromMilliseconds(300));
        batchesCount.ShouldBe(1);
        connectionsCount.ShouldBe(0);
        reconnecting.IsCompleted.ShouldBe(scenario != "reconnect");
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(scenario == "reconnect" ? 3 : 5);

        released.SetResult();
        await reconnecting.WaitAsync(timeout);

        if (scenario == "reconnect")
            await PublishAsync(4, 5);

        await AsyncTestingUtil.WaitAsync(() => completedBatches.Count > 0, timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        completedBatches.ShouldHaveSingleItem().ShouldBe(["1", "2", "3", "4", "5"]);
        overlappingBatchesCount.ShouldBe(0);
        connectionsCount.ShouldBe(scenario == "stop" ? 0 : 1);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);

        async Task PublishAsync(params int[] numbers)
        {
            foreach (int number in numbers)
            {
                await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{number}" });
            }
        }
    }

    // The rollback of the next message ends the channel, but its restart is pending as long as the previous batch is being processed
    [Theory]
    [InlineData("rollback")]
    [InlineData("stop")]
    [InlineData("reconnect")]
    public async Task Batch_ShouldBeConsumedAgainOnlyOncePreviousBatchIsProcessed_WhenRestartIsPending(string scenario)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource batchReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<string?> receivedMessages = [];
        int batchesCount = 0;
        int failuresCount = 0;
        int activeBatchesCount = 0;
        int overlappingBatchesCount = 0;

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
                        .EnableBatchProcessing(10, TimeSpan.FromMilliseconds(200))
                        .OnError(policy => policy.Retry(1))))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 1,
                    async (context, next, cancellationToken) =>
                    {
                        // The second message fails once
                        if (logEventsCollector.ContainsSequenceCompleting("BatchSequence") && Interlocked.Increment(ref failuresCount) == 1)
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
                    receivedMessages.Add(message.ContentEventOne);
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
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
        await batchReady.Task.WaitAsync(timeout);
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping, timeout);
        logEventsCollector.ContainsChannelStopping().ShouldBeTrue();
        Task reconnecting = Task.CompletedTask;

        if (scenario == "stop")
        {
            await consumer.StopAsync(false).AsTask().WaitAsync(timeout);
            await consumer.StartAsync().AsTask().WaitAsync(timeout);
        }
        else if (scenario == "reconnect")
        {
            reconnecting = consumer.Client.ReconnectAsync().AsTask();
        }

        // Leave the time to consume the messages again
        await AsyncTestingUtil.WaitAsync(() => batchesCount > 1, TimeSpan.FromMilliseconds(300));
        batchesCount.ShouldBe(1);

        released.SetResult();
        await reconnecting.WaitAsync(timeout);
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count >= 3, timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        // The first batch precedes the message that is rolled back: it's still acknowledged
        receivedMessages.ShouldBe(["1", "2", "3"]);
        overlappingBatchesCount.ShouldBe(0);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    // The message refused by a batch that the subscriber left early belongs to the next batch, even if the consumer is stopped before the
    // left batch is acknowledged
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Used only while the first batch is enumerated")]
    public async Task Batch_ShouldConsumeRefusedMessageAgain_WhenConsumerIsStoppedWhileCommittingBatchLeftEarly()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TestingCollection<List<string?>> receivedBatches = [];
        ConcurrentQueue<string?> readMessages = new();
        LogEventsCollector logEventsCollector = new();
        using CancellationTokenSource leaveTokenSource = new();
        TaskCompletionSource secondMessageAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource left = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource thirdMessagePushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource subscriberReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource committing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource commitReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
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
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1, HoldCommitAsync))
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1, TrackMessageAsync)));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> list = [];
            receivedBatches.Add(list);
            bool isFirstBatch = receivedBatches.Count == 1;

            try
            {
                await foreach (TestEventOne message in batch.WithCancellation(isFirstBatch ? leaveTokenSource.Token : CancellationToken.None))
                {
                    list.Add(message.ContentEventOne);
                }
            }
            catch (OperationCanceledException) when (isFirstBatch)
            {
                left.TrySetResult();
                await subscriberReleased.Task.WaitAsync(timeout);
            }
        }

        // Holds the commit before anything is acknowledged
        ValueTask HoldCommitAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            context.TransactionManager.Committing.AddHandler(async _ =>
            {
                committing.TrySetResult();
                await commitReleased.Task.WaitAsync(timeout, CancellationToken.None);
            });

            return next(context, cancellationToken);
        }

        async ValueTask TrackMessageAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            string? content = ((IInboundEnvelope<TestEventOne>)context.Envelope).Message?.ContentEventOne;
            readMessages.Enqueue(content);

            ValueTask adding = next(context, cancellationToken);

            // The call returns once the message was pushed and waits for the subscriber
            if (content == "3")
                thirdMessagePushed.TrySetResult();

            await adding;

            if (content == "2")
                secondMessageAdded.TrySetResult();
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        // The subscriber leaves while waiting for the third message
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await secondMessageAdded.Task.WaitAsync(timeout);
        await leaveTokenSource.CancelAsync();
        await left.Task.WaitAsync(timeout);

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await thirdMessagePushed.Task.WaitAsync(timeout);
        logEventsCollector.ContainsSequenceAddCanceled("BatchSequence").ShouldBeFalse();

        subscriberReleased.SetResult();
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.ContainsSequenceAddCanceled("BatchSequence"), timeout);
        logEventsCollector.ContainsSequenceAddCanceled("BatchSequence").ShouldBeTrue();

        await committing.Task.WaitAsync(timeout);
        await consumer.StopAsync(false).AsTask().WaitAsync(timeout);
        commitReleased.SetResult();
        await consumer.StopAsync().AsTask().WaitAsync(timeout);

        // Only the messages of the batch are acknowledged
        await AsyncTestingUtil.WaitAsync(() => DefaultClientSession.GetPendingMessagesCount() == 1, timeout);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);
        receivedBatches.ShouldBe([["1", "2"]]);
        readMessages.ShouldBe(["1", "2", "3"]);

        await consumer.StartAsync().AsTask().WaitAsync(timeout);
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "4" });
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "5" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        receivedBatches.ShouldBe([["1", "2"], ["3", "4", "5"]]);
        readMessages.ShouldBe(["1", "2", "3", "3", "4", "5"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "Seeded, to repeat the same calls")]
    public async Task Batch_ShouldNeverOverlapNorLoseMessages_WhenConsumerIsRandomlyStoppedAndReconnected(int seed)
    {
        const int iterationsCount = 40;
        const int messagesPerIteration = 5;
        TimeSpan timeout = TimeSpan.FromSeconds(20);
        ConcurrentDictionary<string, bool> processedMessages = new();
        int activeBatchesCount = 0;
        int overlappingBatchesCount = 0;
        int enumeratedBatchesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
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
                        .EnableBatchProcessing(3, TimeSpan.FromMilliseconds(20))
                        .OnError(policy => policy.Retry(10))))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
            .Services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>());

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            if (Interlocked.Increment(ref activeBatchesCount) > 1)
                Interlocked.Increment(ref overlappingBatchesCount);

            try
            {
                List<string> contents = [];

                await foreach (TestEventOne message in batch)
                {
                    contents.Add(message.ContentEventOne!);
                }

                if (Interlocked.Increment(ref enumeratedBatchesCount) % 5 == 0)
                    throw new InvalidOperationException("Retry!");

                contents.ForEach(content => processedMessages.TryAdd(content, true));
            }
            finally
            {
                // Ignores its cancellation, for longer than the time between two calls in some cases
                await Task.Delay(enumeratedBatchesCount % 4 == 0 ? 40 : 2, CancellationToken.None);
                Interlocked.Decrement(ref activeBatchesCount);
            }
        }

        MqttConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<MqttConsumer>().Single();
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        RecordingMqttNetClientFactory clientFactory =
            (RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>();
        Random random = new(seed);

        for (int i = 0; i < iterationsCount; i++)
        {
            for (int j = 0; j < messagesPerIteration; j++)
            {
                await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}-{j}" });
            }

            await Task.Delay(random.Next(15));

            switch (random.Next(6))
            {
                case 0:
                    await consumer.StopAsync().AsTask().WaitAsync(timeout);
                    await consumer.StartAsync().AsTask().WaitAsync(timeout);
                    break;
                case 1:
                    await consumer.StopAsync(false).AsTask().WaitAsync(timeout);
                    await consumer.StartAsync().AsTask().WaitAsync(timeout);
                    break;
                case 2:
                    await consumer.Client.DisconnectAsync().AsTask().WaitAsync(timeout);
                    await consumer.Client.ConnectAsync().AsTask().WaitAsync(timeout);
                    await WaitUntilConnectedAsync();
                    break;
                case 3:
                    await consumer.Client.ReconnectAsync().AsTask().WaitAsync(timeout);
                    await WaitUntilConnectedAsync();
                    break;
                case 4:
                    await consumer.StopAsync(random.Next(2) == 0).AsTask().WaitAsync(timeout);
                    clientFactory.LoseConnection(DefaultClientId);

                    if (random.Next(2) == 0)
                        await consumer.Client.ReconnectAsync().AsTask().WaitAsync(timeout);

                    await AsyncTestingUtil.WaitAsync(() => consumer.Client.IsConnected, timeout);
                    consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
                    await consumer.StartAsync().AsTask().WaitAsync(timeout);
                    await WaitUntilConnectedAsync();
                    break;
                default:
                    clientFactory.LoseConnection(DefaultClientId);
                    await WaitUntilConnectedAsync();
                    break;
            }
        }

        await AsyncTestingUtil.WaitAsync(() => processedMessages.Count == iterationsCount * messagesPerIteration, timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        processedMessages.Count.ShouldBe(iterationsCount * messagesPerIteration);
        overlappingBatchesCount.ShouldBe(0);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);

        async Task WaitUntilConnectedAsync()
        {
            await AsyncTestingUtil.WaitAsync(
                () => consumer.StatusInfo.Status is ConsumerStatus.Connected or ConsumerStatus.Consuming,
                timeout);
            consumer.StatusInfo.Status.ShouldBeOneOf(ConsumerStatus.Connected, ConsumerStatus.Consuming);
        }
    }
}
