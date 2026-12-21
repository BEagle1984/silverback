// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Publishing;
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
}
