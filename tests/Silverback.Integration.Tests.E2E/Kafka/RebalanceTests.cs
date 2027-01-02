// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers.Subscriptions;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Tests.Integration.E2E.Util;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class RebalanceTests : KafkaTests
{
    public RebalanceTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(25)]
    public async Task Rebalance_ShouldConsumeAgainAfterRebalance_WhenUsingDefaultAssignmentStrategy(int assignmentDelayMilliseconds)
    {
        PartitionCallbacksHandler partitionCallbacksHandler = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddKafka(kafka => kafka.AddCallback(partitionCallbacksHandler))
                .AddMockedKafka(mockOptions => mockOptions
                    .WithDefaultPartitionsCount(5)
                    .DelayPartitionsAssignment(TimeSpan.FromMilliseconds(assignmentDelayMilliseconds)))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = i });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(5);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);

        consumers[0].Client.Assignment.Count.ShouldBe(5);
        partitionCallbacksHandler.CurrentPartitions[consumers[0]].Count.ShouldBe(5);
        consumers[1].Client.Assignment.Count.ShouldBe(0);
        partitionCallbacksHandler.RevokedPartitions.ShouldNotContainKey(consumers[1]);
        partitionCallbacksHandler.CurrentPartitions.ShouldNotContainKey(consumers[1]);

        await consumers[1].Client.ConnectAsync();

        // Connecting schedules the rebalance; publish the next wave only after assignment completes
        await Helper.WaitUntilAllMessagesAreCommittedAsync();
        await AsyncTestingUtil.WaitAsync(() => consumers[0].Client.Assignment.Count == 3 && consumers[1].Client.Assignment.Count == 2);

        consumers[0].Client.Assignment.Count.ShouldBe(3);
        consumers[1].Client.Assignment.Count.ShouldBe(2);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = i });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(10);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(10);

        consumers[0].Client.Assignment.Count.ShouldBe(3);
        partitionCallbacksHandler.RevokedPartitions[consumers[0]].Count.ShouldBe(5);
        partitionCallbacksHandler.CurrentPartitions[consumers[0]].Count.ShouldBe(3);
        consumers[1].Client.Assignment.Count.ShouldBe(2);
        partitionCallbacksHandler.RevokedPartitions.ShouldNotContainKey(consumers[1]);
        partitionCallbacksHandler.CurrentPartitions[consumers[1]].Count.ShouldBe(2);
        consumers.ShouldAllBe(consumer => consumer.StatusInfo.Status >= ConsumerStatus.Connected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(25)]
    public async Task Rebalance_ShouldConsumeAgainAfterRebalance_WhenUsingCooperativeAssignmentStrategy(int assignmentDelayMilliseconds)
    {
        PartitionCallbacksHandler partitionCallbacksHandler = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddKafka(kafka => kafka.AddCallback(partitionCallbacksHandler))
                .AddMockedKafka(mockOptions => mockOptions
                    .WithDefaultPartitionsCount(5)
                    .DelayPartitionsAssignment(TimeSpan.FromMilliseconds(assignmentDelayMilliseconds)))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = i });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(5);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);

        consumers[0].Client.Assignment.Count.ShouldBe(5);
        partitionCallbacksHandler.CurrentPartitions[consumers[0]].Count.ShouldBe(5);
        consumers[1].Client.Assignment.Count.ShouldBe(0);
        partitionCallbacksHandler.RevokedPartitions.ShouldNotContainKey(consumers[1]);
        partitionCallbacksHandler.CurrentPartitions.ShouldNotContainKey(consumers[1]);

        await consumers[1].Client.ConnectAsync();

        // Connecting schedules the rebalance; publish the next wave only after assignment completes
        await Helper.WaitUntilAllMessagesAreCommittedAsync();
        await AsyncTestingUtil.WaitAsync(() => consumers[0].Client.Assignment.Count == 3 && consumers[1].Client.Assignment.Count == 2);

        consumers[0].Client.Assignment.Count.ShouldBe(3);
        consumers[1].Client.Assignment.Count.ShouldBe(2);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = i });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(10);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(10);

        consumers[0].Client.Assignment.Count.ShouldBe(3);
        partitionCallbacksHandler.RevokedPartitions[consumers[0]].Count.ShouldBe(2);
        partitionCallbacksHandler.CurrentPartitions[consumers[0]].Count.ShouldBe(3);
        consumers[1].Client.Assignment.Count.ShouldBe(2);
        partitionCallbacksHandler.RevokedPartitions.ShouldNotContainKey(consumers[1]);
        partitionCallbacksHandler.CurrentPartitions[consumers[1]].Count.ShouldBe(2);
        consumers.ShouldAllBe(consumer => consumer.StatusInfo.Status >= ConsumerStatus.Connected);
    }

    [Fact]
    public async Task Rebalance_ShouldHandOverPartitionsOfDisconnectedConsumer_WhenUsingCooperativeAssignmentStrategy()
    {
        LogEventsCollector logEventsCollector = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(5)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await AsyncTestingUtil.WaitAsync(() => consumers.All(consumer => consumer.Client.Assignment.Count > 0));

        Stopwatch stopwatch = Stopwatch.StartNew();
        await consumers[1].Client.DisconnectAsync();
        stopwatch.Stop();

        await AsyncTestingUtil.WaitAsync(() => consumers[0].Client.Assignment.Count == 5);

        consumers[0].Client.Assignment.Count.ShouldBe(5);
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        logEventsCollector.Contains(KafkaLogEvents.ConsumerLeaveGroupTimeout.EventId, "").ShouldBeFalse();
    }

    [Fact]
    public async Task Rebalance_ShouldConsumeAssignedPartition_WhenConsumerIsRestartedWhileRebalancing()
    {
        StopDuringRebalanceCallback stopDuringRebalanceCallback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddKafka(kafka => kafka.AddCallback(stopDuringRebalanceCallback))
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        stopDuringRebalanceCallback.JoiningConsumer = consumers[1];

        await consumers[0].Client.ConnectAsync();

        // Completes once the poll that invoked the callback returned
        Task stopping = await stopDuringRebalanceCallback.Stopping.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        await consumers[0].StartAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(1);
        consumers[0].Client.Assignment.Count.ShouldBe(1);
        consumers[1].Client.Assignment.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebalance_ShouldConsumeAssignedPartitions_WhenConsumerIsStoppedWhileTheyAreAssigned(bool startWhileAssigning)
    {
        StopWhileAssigningCallback stopWhileAssigningCallback = new(startWhileAssigning);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback(stopWhileAssigningCallback)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        await consumer.Client.ConnectAsync();
        await stopWhileAssigningCallback.Stopped.WaitAsync(TimeSpan.FromSeconds(10));

        if (!startWhileAssigning)
            await consumer.StartAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 9; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(9);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(9);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The handler must see the change")]
    public async Task Rebalance_ShouldConsumeAssignedPartitionsOnceConnectedAgain_WhenDisconnectFailsWhileTheyAreAssigned()
    {
        HoldWhileConnectedCallback holdWhileConnectedCallback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback(holdWhileConnectedCallback)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        bool isDisconnectFailing = true;

        consumer.Client.Disconnecting.AddHandler(async _ =>
        {
            await holdWhileConnectedCallback.Returned.WaitAsync(TimeSpan.FromSeconds(10));

            if (isDisconnectFailing)
                throw new InvalidOperationException("The disconnect fails once.");
        });

        await consumer.Client.ConnectAsync();
        await holdWhileConnectedCallback.Invoked.WaitAsync(TimeSpan.FromSeconds(10));
        await Should.ThrowAsync<InvalidOperationException>(() => consumer.Client.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));

        isDisconnectFailing = false;
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        await consumer.Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 9; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(9);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(9);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The handler must see the change")]
    public async Task Rebalance_ShouldNotSkipStoredOffsets_WhenDisconnectFailsWhilePartitionsAreAssigned()
    {
        HoldWhileConnectedCallback holdWhileConnectedCallback = new() { IsEnabled = false };

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3))
                .AddInMemoryKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AutoResetOffsetToEarliest()
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UseMemory())
                    .AddCallback(holdWhileConnectedCallback)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await ProduceAndWaitAsync(1, 5);
        await consumer.Client.DisconnectAsync();

        holdWhileConnectedCallback.IsEnabled = true;
        bool isDisconnectFailing = true;
        consumer.Client.Disconnecting.AddHandler(async _ =>
        {
            if (!isDisconnectFailing)
                return;

            await holdWhileConnectedCallback.Returned.WaitAsync(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("The disconnect fails once.");
        });

        await consumer.Client.ConnectAsync();
        await holdWhileConnectedCallback.Invoked.WaitAsync(TimeSpan.FromSeconds(10));
        await Should.ThrowAsync<Exception>(() => consumer.Client.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));

        isDisconnectFailing = false;
        await consumer.Client.ConnectAsync();
        await consumer.StartAsync();
        await ProduceAndWaitAsync(6, 8);

        Helper.Spy.InboundEnvelopes
            .Select(envelope => ((TestEventOne)envelope.Message!).ContentEventOne)
            .ShouldBe(["1", "2", "3", "4", "5", "6", "7", "8"], ignoreOrder: true);

        async Task ProduceAndWaitAsync(int first, int last)
        {
            for (int i = first; i <= last; i++)
            {
                await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
            }

            await Helper.WaitUntilAllMessagesAreConsumedAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebalance_ShouldConsumeEveryMessageOnce_WhenRebalanceCallbackFails(bool failWhenRevoking)
    {
        FailingRebalanceCallback failingRebalanceCallback = new(failWhenRevoking);
        ConcurrentQueue<string?> receivedMessages = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddKafka(kafka => kafka.AddCallback(failingRebalanceCallback))
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(4))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        async Task HandleMessage(TestEventOne message)
        {
            receivedMessages.Enqueue(message.ContentEventOne);

            if (receivedMessages.Count > 2)
                return;

            // When revoking, the first message of each partition is still being processed, and the next ones are buffered, when the
            // consumer polls again after the callback failed
            await failingRebalanceCallback.Failed.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(300);
        }

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => consumers[0].Client.Assignment.Count == 4);

        // The first two partitions are kept by the first consumer when the other one joins the group
        IProducer[] producers =
        [
            .. Enumerable.Range(0, 2).Select(partition => Helper.GetProducer(producer => producer
                .WithBootstrapServers("PLAINTEXT://e2e")
                .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition))))
        ];

        for (int i = 1; i <= 12; i++)
        {
            await producers[i % 2].ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count >= 2);

        await consumers[1].Client.ConnectAsync();
        await failingRebalanceCallback.Failed.WaitAsync(TimeSpan.FromSeconds(10));
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.Count.ShouldBe(12);
        receivedMessages.Distinct().Count().ShouldBe(12);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(12);
    }

    [Fact]
    public async Task Rebalance_ShouldNotConsumeCommittedMessagesAgain_WhenPreviousOwnerIsStillProcessing()
    {
        ConcurrentQueue<string?> receivedMessages = new();
        TaskCompletionSource processingCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .DisableAutoCommit()
                    .CommitOffsetEach(100)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .DisableAutoCommit()
                    .CommitOffsetEach(100)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        async Task HandleMessage(TestEventOne message)
        {
            receivedMessages.Enqueue(message.ContentEventOne);

            if (message.ContentEventOne == "2")
                await processingCompletionSource.Task;
        }

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        // The last partition is the one moved to the consumer joining the group
        IProducer producer = Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, 1)));

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 2);

        // The revocation waits for the second message, then commits the first one
        await consumers[1].Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => consumers[0].StatusInfo.Status == ConsumerStatus.Started);

        // Let the other consumer poll while the revocation is still pending
        await Task.Delay(200);

        processingCompletionSource.SetResult();

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "3" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        consumers[1].Client.Assignment.ShouldBe([new TopicPartition(DefaultTopicName, 1)]);
        receivedMessages.Count(message => message == "1").ShouldBe(1);
        receivedMessages.ShouldContain("3");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rebalance_ShouldRefuseLateCommitAndConsumeAgain_WhenPartitionIsLostWhileProcessing(bool processPartitionsIndependently)
    {
        ConcurrentQueue<string?> receivedMessages = new();
        ConcurrentQueue<string?> processedMessages = new();
        PartitionCallbacksHandler partitionCallbacksHandler = new();
        TaskCompletionSource[] completionSources =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer =>
                {
                    consumer
                        .WithGroupId(DefaultGroupId)
                        .AddCallback(partitionCallbacksHandler)
                        .CommitOffsetEach(1)
                        .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName));

                    if (!processPartitionsIndependently)
                        consumer.ProcessAllPartitionsTogether();
                }))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        async Task HandleMessage(TestEventOne message)
        {
            receivedMessages.Enqueue(message.ContentEventOne);
            int receivedCount = receivedMessages.Count;

            if (receivedCount <= completionSources.Length)
                await completionSources[receivedCount - 1].Task.WaitAsync(TimeSpan.FromSeconds(30));

            processedMessages.Enqueue(message.ContentEventOne);
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 1);

        ((IInternalMockedConsumerGroup)DefaultConsumerGroup).LoseAssignment(new TopicPartition(DefaultTopicName, 0));

        // The partition is assigned again while the message is still being processed
        await AsyncTestingUtil.WaitAsync(() =>
            partitionCallbacksHandler.RevokedPartitions.ContainsKey(consumer) && consumer.StatusInfo.Status == ConsumerStatus.Connected);
        partitionCallbacksHandler.RevokedPartitions[consumer].Count.ShouldBe(1);
        partitionCallbacksHandler.CurrentPartitions[consumer].Count.ShouldBe(1);
        processedMessages.ShouldBeEmpty();

        completionSources[0].SetResult();
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 2);

        // The first processing is completed, and its commit was refused
        processedMessages.Count.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        completionSources[1].SetResult();
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["1", "1", "2"]);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
    }

    [Fact]
    public async Task Rebalance_ShouldRevokePartitionsAndCommit_WhenStaticMemberDisconnects()
    {
        PartitionCallbacksHandler partitionCallbacksHandler = new();
        int receivedMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback(partitionCallbacksHandler)
                    .WithGroupInstanceId("static-member")
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventWithKafkaKey>(HandleMessage));

        void HandleMessage(TestEventWithKafkaKey dummy) => Interlocked.Increment(ref receivedMessages);

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = i });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        receivedMessages.ShouldBe(5);

        await consumer.Client.DisconnectAsync();

        // The static member doesn't unsubscribe, to keep its membership: closing it revokes its assignment and commits its offsets
        partitionCallbacksHandler.RevokedPartitions[consumer].Count.ShouldBe(3);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    [Fact]
    public async Task Rebalance_ShouldCommitPendingOffsets()
    {
        int receivedMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(5))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(10)
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(10)
                    .Consume<TestEventWithKafkaKey>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventWithKafkaKey>(HandleMessage));

        void HandleMessage(TestEventWithKafkaKey dummy) => Interlocked.Increment(ref receivedMessages);

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = i });
        }

        await AsyncTestingUtil.WaitAsync(() => receivedMessages == 5);

        receivedMessages.ShouldBe(5);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        await consumers[1].Client.ConnectAsync();

        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 5);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    [Fact]
    public async Task Rebalance_ShouldAbortPendingBatchesAndConsumeAgainAfterRebalance()
    {
        TestingCollection<List<TestEventOne>> receivedBatches = [];
        int completedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(5))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(10)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(10))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatch));

        async ValueTask HandleBatch(IAsyncEnumerable<TestEventOne> eventsStream)
        {
            List<TestEventOne> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in eventsStream)
            {
                list.Add(message);
            }

            Interlocked.Increment(ref completedBatches);
        }

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        // Produce 1 1/2 batches per partition
        for (int i = 1; i <= 15; i++)
        {
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 0)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 2)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 3)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 4)]);
        }

        await AsyncTestingUtil.WaitAsync(() => receivedBatches.Sum(batch => batch.Count) == 15 * 5);

        receivedBatches.Count.ShouldBe(10);
        completedBatches.ShouldBe(5);
        receivedBatches.Sum(batch => batch.Count).ShouldBe(15 * 5);

        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 10 * 5);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(10 * 5);

        // Connect the second consumer to trigger the rebalance
        await consumers[1].Client.ConnectAsync();

        await AsyncTestingUtil.WaitAsync(() => receivedBatches.Sum(batch => batch.Count) == 20 * 5);

        receivedBatches.Count.ShouldBe(15);
        completedBatches.ShouldBe(5);
        receivedBatches.Sum(batch => batch.Count).ShouldBe(20 * 5);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(10 * 5);

        // Produce another half batch per partition
        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 0)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 2)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 3)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 4)]);
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedBatches.Count.ShouldBe(15);
        completedBatches.ShouldBe(10);
        receivedBatches.Sum(batch => batch.Count).ShouldBe(25 * 5);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(20 * 5);
    }

    [Fact]
    public async Task Rebalance_ShouldAbortPendingBatchesAndConsumeAgainAfterRebalance_WhenUsingCooperativeAssignmentStrategy()
    {
        TestingCollection<List<TestEventOne>> receivedBatches = [];
        int completedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(5))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(10)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .WithCooperativeStickyPartitionAssignmentStrategy()
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(10))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatch));

        async ValueTask HandleBatch(IAsyncEnumerable<TestEventOne> eventsStream)
        {
            List<TestEventOne> list = [];
            receivedBatches.Add(list);

            await foreach (TestEventOne message in eventsStream)
            {
                list.Add(message);
            }

            Interlocked.Increment(ref completedBatches);
        }

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        // Produce 1 1/2 batches per partition
        for (int i = 1; i <= 15; i++)
        {
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 0)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 2)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 3)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 4)]);
        }

        await AsyncTestingUtil.WaitAsync(() => receivedBatches.Sum(batch => batch.Count) == 15 * 5);

        receivedBatches.Count.ShouldBe(10);
        completedBatches.ShouldBe(5);
        receivedBatches.Sum(batch => batch.Count).ShouldBe(15 * 5);

        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 10 * 5);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(10 * 5);

        // Connect the second consumer to trigger the rebalance
        await consumers[1].Client.ConnectAsync();

        await AsyncTestingUtil.WaitAsync(() => receivedBatches.Sum(batch => batch.Count) == (15 * 5) + (5 * 2));

        receivedBatches.Count.ShouldBe(12); // cooperative assignment -> only half of the partitions are reassigned
        completedBatches.ShouldBe(5);
        receivedBatches.Sum(batch => batch.Count).ShouldBe((15 * 5) + (5 * 2));

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(10 * 5);

        // Produce another half batch per reassigned partition
        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 0)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 2)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 3)]);
            await producer.ProduceAsync(new TestEventOne(), [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 4)]);
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedBatches.Count.ShouldBe(12);
        completedBatches.ShouldBe(10);
        receivedBatches.Sum(batch => batch.Count).ShouldBe((20 * 5) + (5 * 2));

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(20 * 5);
    }

    [Fact]
    public async Task Rebalance_ShouldAbortChunkSequenceAndNotCommit_WhenRebalancingWithIncompleteJson()
    {
        TestEventOne message = new() { ContentEventOne = "Message 1" };
        byte[] rawMessage = DefaultSerializers.Json.SerializeToBytes(message);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.RawProduceAsync(
            [.. rawMessage.Take(5)],
            [
                .. HeadersHelper.GetChunkHeaders("1", 0, typeof(TestEventOne)),
                new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)
            ]);
        await producer.RawProduceAsync(
            [.. rawMessage.Skip(5).Take(5)],
            [
                .. HeadersHelper.GetChunkHeaders("1", 1, typeof(TestEventOne)),
                new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)
            ]);
        await producer.RawProduceAsync(
            [.. rawMessage.Skip(10).Take(5)],
            [
                .. HeadersHelper.GetChunkHeaders("1", 2, typeof(TestEventOne)),
                new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)
            ]);

        await AsyncTestingUtil.WaitAsync(() => consumers.Sum(consumer => consumer.StatusInfo.ConsumedMessagesCount) >= 3);
        consumers.Sum(consumer => consumer.StatusInfo.ConsumedMessagesCount).ShouldBe(3);

        await consumers[1].Client.ConnectAsync(); // This triggers a rebalance
        await AsyncTestingUtil.WaitAsync(() => consumers[1].StatusInfo.Status >= ConsumerStatus.Connected);

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(0);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        await producer.RawProduceAsync(
            [.. rawMessage.Skip(15)],
            [
                .. HeadersHelper.GetChunkHeaders("1", 3, true, typeof(TestEventOne)),
                new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)
            ]);

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        consumers.Sum(consumer => consumer.StatusInfo.ConsumedMessagesCount).ShouldBe(7);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(4);
    }

    [Fact]
    public async Task Rebalance_ShouldAbortChunkSequenceAndNotCommit_WhenRebalancingWithIncompleteBinaryMessage()
    {
        byte[] rawMessage = BytesUtil.GetRandomBytes();
        int aborted = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        async ValueTask HandleMessage(BinaryMessage binaryMessage)
        {
            try
            {
                await binaryMessage.Content.ReadAllAsync();
            }
            catch (OperationCanceledException)
            {
                aborted++;
                throw;
            }
        }

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.RawProduceAsync(
            [.. rawMessage.Take(5)],
            HeadersHelper.GetChunkHeaders("1", 0, 3));
        await producer.RawProduceAsync(
            [.. rawMessage.Skip(5).Take(5)],
            HeadersHelper.GetChunkHeaders("1", 1, 3));

        await AsyncTestingUtil.WaitAsync(() => consumers.Sum(consumer => consumer.StatusInfo.ConsumedMessagesCount) >= 2);
        consumers.Sum(consumer => consumer.StatusInfo.ConsumedMessagesCount).ShouldBe(2);

        await consumers[1].Client.ConnectAsync(); // This triggers a rebalance
        await AsyncTestingUtil.WaitAsync(() => aborted == 1);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
        aborted.ShouldBe(1);

        await producer.RawProduceAsync(
            [.. rawMessage.Skip(10)],
            HeadersHelper.GetChunkHeaders("1", 2, 3));

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        consumers.Sum(consumer => consumer.StatusInfo.ConsumedMessagesCount).ShouldBe(5);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
        aborted.ShouldBe(1);
    }

    // The shared channel keeps one of the partitions, whose failed message is consumed again
    [Fact]
    public async Task Rebalance_ShouldNotWaitForRetryDelay_WhenRevokingSomePartitionsOfSharedChannel()
    {
        LogEventsCollector logEventsCollector = new();
        ConcurrentDictionary<string, int> tryCounts = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(ConfigureConsumer)
                .AddConsumer(ConfigureConsumer))
            .AddDelegateSubscriber<IInboundEnvelope<BinaryMessage>>(HandleMessage));

        static void ConfigureConsumer(KafkaConsumerConfigurationBuilder consumer) => consumer
            .WithGroupId(DefaultGroupId)
            .CommitOffsetEach(1)
            .ProcessAllPartitionsTogether()
            .WithCooperativeStickyPartitionAssignmentStrategy()
            .Consume<BinaryMessage>(endpoint => endpoint
                .ConsumeFrom(DefaultTopicName)
                .OnError(policy => policy.Retry(10, retry => retry.WithInterval(TimeSpan.FromMinutes(1)))));

        void HandleMessage(IInboundEnvelope<BinaryMessage> envelope)
        {
            if (tryCounts.AddOrUpdate(envelope.GetKafkaKey()!, 1, (_, count) => count + 1) == 1 && tryCounts.Count == 1)
                throw new InvalidOperationException("Retry!");
        }

        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[0].Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => consumers[0].Client.Assignment.Count == 2);

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 2; i++)
        {
            await producer.RawProduceAsync(
                BytesUtil.GetRandomBytes(),
                [
                    .. HeadersHelper.GetHeaders(i.ToString(CultureInfo.InvariantCulture)),
                    new MessageHeader(KafkaMessageHeaders.DestinationPartition, i)
                ]);
        }

        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryDelayWaiting);
        logEventsCollector.ContainsRetryDelayWaiting().ShouldBeTrue();

        // This triggers the revocation of one of the two partitions
        await consumers[1].Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(
            () => consumers.All(consumer => consumer.Client.Assignment.Count == 1),
            TimeSpan.FromSeconds(10));

        consumers.ShouldAllBe(consumer => consumer.Client.Assignment.Count == 1);

        await Helper.WaitUntilAllMessagesAreCommittedAsync(TimeSpan.FromSeconds(10));

        tryCounts.Keys.ShouldBe(["0", "1"], ignoreOrder: true);
        tryCounts.Values.ShouldBe([1, 2], ignoreOrder: true);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
    }

    // The revocation doesn't cancel the token passed to the subscriber, unlike the consumer stop. The exceptions of the asynchronous
    // handlers and of the subscribers invoked in parallel are wrapped in an AggregateException.
    [Theory]
    [InlineData(false, "subscriber")]
    [InlineData(true, "subscriber")]
    [InlineData(false, "parallel subscribers")]
    [InlineData(false, "asynchronous Committing handler")]
    [InlineData(true, "asynchronous Committing handler")]
    public async Task Rebalance_ShouldConsumeAgainWithoutApplyingErrorPolicies_WhenProcessingIsCanceledDuringRevocation(
        bool isBatch,
        string canceledCode)
    {
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource messageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int tryCount = 0;
        int parallelTryCount = 0;
        int failingTryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .CommitOffsetEach(1)
                        .Consume<TestEventOne>(endpoint =>
                        {
                            endpoint
                                .ConsumeFrom(DefaultTopicName)
                                .OnError(policy => policy.Retry(retry => retry
                                    .ApplyWhen((_, exception) => exception.GetBaseException() is InvalidOperationException)
                                    .WithInterval(TimeSpan.FromMinutes(1))));

                            if (isBatch)
                                endpoint.EnableBatchProcessing(1);
                        })));

            DelegateSubscriptionOptions subscriptionOptions = new() { IsExclusive = canceledCode != "parallel subscribers" };

            if (isBatch)
                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, ISilverbackContext>(HandleBatchAsync);
            else
                builder.AddDelegateSubscriber<TestEventOne, ISilverbackContext>(HandleMessageAsync, subscriptionOptions);

            if (canceledCode == "parallel subscribers")
                builder.AddDelegateSubscriber<TestEventOne>(HandleMessageInParallelAsync, subscriptionOptions);
        });

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, ISilverbackContext context)
        {
            List<TestEventOne> messages = await batch.ToListAsync();
            await HandleMessageAsync(messages.Single(), context);
        }

        async Task HandleMessageInParallelAsync(TestEventOne message)
        {
            if (message.ContentEventOne == "Cancel" && Interlocked.Increment(ref parallelTryCount) == 1)
                await CancelProcessingAsync();
        }

        async Task HandleMessageAsync(TestEventOne message, ISilverbackContext context)
        {
            if (message.ContentEventOne == "Fail")
            {
                if (Interlocked.Increment(ref failingTryCount) == 1)
                    throw new InvalidOperationException("Retry!");

                return;
            }

            if (Interlocked.Increment(ref tryCount) > 1)
                return;

            if (canceledCode == "asynchronous Committing handler")
            {
                context.GetConsumerPipelineContext().TransactionManager.Committing
                    .AddHandler(async _ => await CancelProcessingAsync());
            }
            else
            {
                await CancelProcessingAsync();
            }
        }

        async Task CancelProcessingAsync()
        {
            messageReceived.TrySetResult();
            await processingCanceled.Task.WaitAsync(TimeSpan.FromSeconds(20));

            throw new OperationCanceledException("The partition is being revoked.");
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(
            new TestEventOne { ContentEventOne = "Cancel" },
            [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 0)]);
        await producer.ProduceAsync(
            new TestEventOne { ContentEventOne = "Fail" },
            [new MessageHeader(KafkaMessageHeaders.DestinationPartition, 1)]);
        await messageReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryDelayWaiting);
        logEventsCollector.ContainsRetryDelayWaiting().ShouldBeTrue();

        // The revocation interrupts the retry delay in the other partition once the reading of both partitions was canceled
        Task rebalance = Task.Run(DefaultConsumerGroup.Rebalance);
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryProcessing);
        logEventsCollector.ContainsRetryProcessing().ShouldBeTrue();
        processingCanceled.SetResult();
        await rebalance.WaitAsync(TimeSpan.FromSeconds(10));

        await Helper.WaitUntilAllMessagesAreCommittedAsync(TimeSpan.FromSeconds(10));

        tryCount.ShouldBe(2);
        failingTryCount.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeFalse();
    }

    [Fact]
    public async Task Rebalance_ShouldNotProcessOtherMessagesOfRevokedPartition_WhenMessageIsBeingProcessed()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> events = new();
        int releasedCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback(new EventsRecordingCallback(events))
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message)
        {
            events.Enqueue(message.ContentEventOne!);
            processing.TrySetResult();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(30));

            if (Interlocked.Increment(ref releasedCount) == 1)
                events.Enqueue("processed");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await processing.Task.WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(
            () => logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[0]@2"),
            timeout);
        logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, $"{DefaultTopicName}[0]@2").ShouldBeTrue();

        DefaultConsumerGroup.Rebalance();
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping, timeout);
        logEventsCollector.ContainsChannelStopping().ShouldBeTrue();
        released.SetResult();
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        // The message completed during the revocation is committed, while the next ones are consumed only once the partition is assigned again
        events.ShouldBe(["0", "processed", "revoked", "1", "2"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    // The shared channel can't read the assigned partition before the failed message is retried
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rebalance_ShouldReadAssignedPartition_WhenAssignedDuringRetryDelayOfSharedChannel(bool hasMessage)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        FakeTimeProvider timeProvider = new();
        LogEventsCollector logEventsCollector = new();
        EndOfPartitionsCallback callback = new();
        TestingCollection<string> receivedMessages = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSingleton<TimeProvider>(timeProvider)
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddKafka(kafka => kafka.AddCallback(callback))
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer("consumer1", ConfigureConsumer)
                .AddConsumer("consumer2", ConfigureConsumer))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        static void ConfigureConsumer(KafkaConsumerConfigurationBuilder consumer) => consumer
            .WithGroupId(DefaultGroupId)
            .CommitOffsetEach(1)
            .EnablePartitionEof()
            .ProcessAllPartitionsTogether()
            .WithCooperativeStickyPartitionAssignmentStrategy()
            .Consume<TestEventOne>(endpoint => endpoint
                .ConsumeFrom(DefaultTopicName)
                .OnError(policy => policy.Retry(retry => retry.WithInterval(TimeSpan.FromMinutes(1)))));

        void HandleMessage(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne!);

            if (receivedMessages.Count == 1)
                throw new InvalidOperationException("Retry!");
        }

        IProducer GetPartitionProducer(Partition partition) => Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition)));

        KafkaConsumer consumer1 = (KafkaConsumer)Helper.GetConsumer("consumer1");
        KafkaConsumer consumer2 = (KafkaConsumer)Helper.GetConsumer("consumer2");
        await AsyncTestingUtil.WaitAsync(() => consumer1.Client.Assignment.Count == 1 && consumer2.Client.Assignment.Count == 1, timeout);
        Partition failingPartition = consumer1.Client.Assignment.ShouldHaveSingleItem().Partition;
        Partition assignedPartition = consumer2.Client.Assignment.ShouldHaveSingleItem().Partition;

        // The message is left to the consumer that is assigned the partition afterwards
        await consumer2.StopAsync().AsTask().WaitAsync(timeout);

        if (hasMessage)
            await GetPartitionProducer(assignedPartition).ProduceAsync(new TestEventOne { ContentEventOne = "first" });

        await GetPartitionProducer(failingPartition).ProduceAsync(new TestEventOne { ContentEventOne = "fail" });
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryDelayWaiting, timeout);
        logEventsCollector.ContainsRetryDelayWaiting().ShouldBeTrue();

        await consumer2.Client.DisconnectAsync().AsTask().WaitAsync(timeout);

        // The first message or the end of the partition is polled while the retry delay is still pending
        string firstResult = $"{DefaultTopicName}[{assignedPartition.Value}]@0 | ConsumerName: consumer1";
        await AsyncTestingUtil.WaitAsync(
            () => logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, firstResult),
            timeout);
        logEventsCollector.Contains(KafkaLogEvents.ConsumingMessage.EventId, firstResult).ShouldBeTrue();
        logEventsCollector.ContainsRetryProcessing().ShouldBeFalse();

        // Repeated, since the delay might start only after the time was advanced
        await AsyncTestingUtil.WaitAsync(
            () =>
            {
                timeProvider.Advance(TimeSpan.FromMinutes(1));

                return logEventsCollector.ContainsRetryProcessing();
            },
            timeout);
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);
        await AsyncTestingUtil.WaitAsync(() => callback.ContainsEnd(consumer1, assignedPartition), timeout);

        receivedMessages.ShouldBe(hasMessage ? ["fail", "fail", "first"] : ["fail", "fail"], ignoreOrder: true);
        callback.ContainsEnd(consumer1, assignedPartition).ShouldBeTrue();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(hasMessage ? 2 : 1);
    }

    // Records the first revocation along with the other events of the test
    private sealed class EventsRecordingCallback : IKafkaPartitionsRevokedCallback
    {
        private readonly ConcurrentQueue<string> _events;

        public EventsRecordingCallback(ConcurrentQueue<string> events)
        {
            _events = events;
        }

        public void OnPartitionsRevoked(KafkaPartitionsRevokedCallbackContext context)
        {
            if (!_events.Contains("revoked"))
                _events.Enqueue("revoked");
        }
    }

    private sealed class EndOfPartitionsCallback : IKafkaPartitionEofCallback
    {
        private readonly ConcurrentQueue<(IKafkaConsumer Consumer, Partition Partition)> _ends = new();

        public bool ContainsEnd(IKafkaConsumer consumer, Partition partition) => _ends.Contains((consumer, partition));

        public Task OnEndOfTopicPartitionReachedAsync(KafkaPartitionEofCallbackContext context)
        {
            _ends.Enqueue((context.Consumer, context.Partition.Partition));

            return Task.CompletedTask;
        }
    }

    // Stops the first consumer from its first assigned callback, which returns only after the rebalance triggered by the other consumer
    // joining the group
    private sealed class StopDuringRebalanceCallback : IKafkaPartitionsAssignedCallback
    {
        private readonly TaskCompletionSource<Task> _stoppingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _joinedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public KafkaConsumer? JoiningConsumer { get; set; }

        public Task<Task> Stopping => _stoppingTaskCompletionSource.Task;

        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
            if (context.Consumer == JoiningConsumer)
            {
                // The consumer joining the group is notified once the new rebalance assigned the partitions
                _joinedTaskCompletionSource.TrySetResult();
            }
            else if (!Stopping.IsCompleted)
            {
                _stoppingTaskCompletionSource.SetResult(context.Consumer.StopAsync().AsTask());

                JoiningConsumer!.Client.ConnectAsync().AsTask().Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                _joinedTaskCompletionSource.Task.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
            }
        }
    }

    // Stops the consumer, and starts it again if requested, before its first assignment is accepted
    private sealed class StopWhileAssigningCallback : IKafkaPartitionsAssignedCallback
    {
        private readonly bool _start;

        private readonly TaskCompletionSource _stoppedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StopWhileAssigningCallback(bool start)
        {
            _start = start;
        }

        public Task Stopped => _stoppedTaskCompletionSource.Task;

        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
            if (Stopped.IsCompleted)
                return;

            context.Consumer.StopAsync(false).AsTask().Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();

            if (_start)
                context.Consumer.StartAsync().AsTask().Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();

            _stoppedTaskCompletionSource.SetResult();
        }
    }

    // Returns from its first invocation only once the client is disconnecting
    private sealed class HoldWhileConnectedCallback : IKafkaPartitionsAssignedCallback
    {
        private readonly TaskCompletionSource _invokedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _returnedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Invoked => _invokedTaskCompletionSource.Task;

        public Task Returned => _returnedTaskCompletionSource.Task;

        public bool IsEnabled { get; set; } = true;

        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
            if (IsEnabled && _invokedTaskCompletionSource.TrySetResult())
            {
                SpinWait.SpinUntil(() => context.Consumer.Client.Status == ClientStatus.Disconnecting, TimeSpan.FromSeconds(10)).ShouldBeTrue();
                _returnedTaskCompletionSource.SetResult();
            }
        }
    }

    // Fails the first time it's invoked for the assigned or for the revoked partitions
    private sealed class FailingRebalanceCallback : IKafkaPartitionsAssignedCallback, IKafkaPartitionsRevokedCallback
    {
        private readonly bool _failWhenRevoking;

        private readonly TaskCompletionSource _failedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FailingRebalanceCallback(bool failWhenRevoking)
        {
            _failWhenRevoking = failWhenRevoking;
        }

        public Task Failed => _failedTaskCompletionSource.Task;

        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
            if (!_failWhenRevoking)
                FailOnce();
        }

        public void OnPartitionsRevoked(KafkaPartitionsRevokedCallbackContext context)
        {
            if (_failWhenRevoking)
                FailOnce();
        }

        private void FailOnce()
        {
            if (_failedTaskCompletionSource.TrySetResult())
                throw new InvalidOperationException("The callback fails once.");
        }
    }

    private sealed class PartitionCallbacksHandler : IKafkaPartitionsAssignedCallback, IKafkaPartitionsRevokedCallback
    {
        public ConcurrentDictionary<IKafkaConsumer, List<TopicPartition>> CurrentPartitions { get; } = new();

        public ConcurrentDictionary<IKafkaConsumer, List<TopicPartition>> RevokedPartitions { get; } = new();

        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
            List<TopicPartition> consumerPartitions = CurrentPartitions.GetOrAdd(
                context.Consumer,
                _ => []);

            consumerPartitions.AddRange(context.Partitions);
        }

        public void OnPartitionsRevoked(KafkaPartitionsRevokedCallbackContext context)
        {
            CurrentPartitions.TryGetValue(context.Consumer, out List<TopicPartition>? consumerPartitions);

            List<TopicPartition> revokedPartitions = RevokedPartitions.GetOrAdd(
                context.Consumer,
                _ => []);

            foreach (TopicPartitionOffset topicPartitionOffset in context.Partitions)
            {
                revokedPartitions.Add(topicPartitionOffset.TopicPartition);
                consumerPartitions?.Remove(topicPartitionOffset.TopicPartition);
            }
        }
    }
}
