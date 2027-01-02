// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

// The partitions are caught up when every message before their end is resolved, except the ones waiting for other messages
public class CatchUpResolvedMessagesTests : KafkaTests
{
    private static readonly TimeSpan CaughtUpTimeout = TimeSpan.FromSeconds(10);

    private readonly Dictionary<int, IProducer> _producers = [];

    public CatchUpResolvedMessagesTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CatchUp_ShouldNotifyOnceMessagesAreRead_WhenCustomSequenceIsOpen(bool isFirstMessageChunked, bool disconnect)
    {
        int receivedCount = 0;
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<TestEventOne>(
            disconnect,
            caughtUpCallback,
            silverback => silverback
                .AddTransientSequenceReader<TripletSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await foreach (TestEventOne dummy in messages)
            {
                Interlocked.Increment(ref receivedCount);
            }
        }

        if (isFirstMessageChunked)
        {
            await ProduceChunkAsync("1", 0, 2);
            await ProduceChunkAsync("1", 1, 2);
        }
        else
        {
            await ProduceAsync("1");
        }

        await ProduceAsync("2");

        await ConnectAndWaitUntilCaughtUpAsync(caughtUpCallback, disconnect);

        await AsyncTestingUtil.WaitAsync(() => receivedCount == 2);
        receivedCount.ShouldBe(2);
        caughtUpCallback.CallsCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatchUp_ShouldNotify_WhenMessagesAreDroppedByBehaviorUpToEndOfPartition(bool disconnect)
    {
        TestingCollection<string?> receivedMessages = [];
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<TestEventOne>(
            disconnect,
            caughtUpCallback,
            silverback => silverback
                .AddSingletonBrokerBehavior(new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.Deserializer + 1,
                    async (context, next, cancellationToken) =>
                    {
                        if (context.Envelope is IInboundEnvelope<TestEventOne> { Message.ContentEventOne: "dropped" })
                            return;

                        await next.Invoke(context, cancellationToken);
                    }))
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne)));

        await ProduceAsync("1", "dropped", "2", "dropped", "dropped");

        await ConnectAndWaitUntilCaughtUpAsync(caughtUpCallback, disconnect);

        receivedMessages.ShouldBe(["1", "2"]);
        caughtUpCallback.CallsCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatchUp_ShouldNotNotifyUntilLastMessageIsProcessed_WhenStoppedAndStartedAgain(bool disconnect)
    {
        int startedCount = 0;
        int processedCount = 0;
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<BinaryMessage>(
            disconnect,
            caughtUpCallback,
            silverback => silverback.AddDelegateSubscriber<BinaryMessage, CancellationToken>(HandleMessageAsync));

        async Task HandleMessageAsync(BinaryMessage message, CancellationToken cancellationToken)
        {
            // The content is read up to its last chunk, but not past it
            byte[] content = new byte[6];
            await message.Content.ShouldNotBeNull().ReadExactlyAsync(content, CancellationToken.None);

            if (Interlocked.Increment(ref startedCount) == 1)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            await message.Content.ReadAllAsync();
            Interlocked.Increment(ref processedCount);
        }

        for (int i = 0; i < 3; i++)
        {
            await ProduceRawAsync([1, 2], HeadersHelper.GetChunkHeaders("1", i, 3));
        }

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        Task caughtUp = consumer.WaitUntilCaughtUpAsync();
        await consumer.Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => startedCount == 1);

        await consumer.StopAsync();

        caughtUp.IsCompleted.ShouldBeFalse();
        caughtUpCallback.CallsCount.ShouldBe(0);

        await consumer.StartAsync();
        await caughtUp.WaitAsync(CaughtUpTimeout);
        await caughtUpCallback.WaitUntilInvokedAsync();

        processedCount.ShouldBe(1);
        caughtUpCallback.CallsCount.ShouldBe(1);

        if (disconnect)
            await WaitUntilDisconnectedAsync(consumer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatchUp_ShouldNotifyOnceReadUpToEndAgain_WhenPartitionIsSoughtBack(bool disconnect)
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource lastMessageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource lastMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<TestEventOne>(
            disconnect,
            caughtUpCallback,
            silverback => silverback.AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "3" && lastMessageReceived.TrySetResult())
                await lastMessageGate.Task.WaitAsync(CaughtUpTimeout);
        }

        await ProduceAsync("1", "2", "3");

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        Task caughtUp = consumer.WaitUntilCaughtUpAsync();
        await consumer.Client.ConnectAsync();
        await lastMessageReceived.Task.WaitAsync(CaughtUpTimeout);

        consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, Offset.Beginning));

        caughtUp.IsCompleted.ShouldBeFalse();

        lastMessageGate.SetResult();
        await caughtUp.WaitAsync(CaughtUpTimeout);
        await caughtUpCallback.WaitUntilInvokedAsync();

        receivedMessages.ShouldBe(["1", "2", "3", "1", "2", "3"]);
        caughtUpCallback.CallsCount.ShouldBe(1);

        if (disconnect)
            await WaitUntilDisconnectedAsync(consumer);
    }

    [Fact]
    public async Task CatchUp_ShouldInvokePartitionEofCallback_WhenLastMessageIsRetried()
    {
        int attempts = 0;
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<TestEventOne>(
            false,
            caughtUpCallback,
            silverback => silverback.AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message)
        {
            if (message.ContentEventOne != "2" || Interlocked.Increment(ref attempts) > 1)
                return;

            // The end was most likely queued behind the message in the meantime, and is discarded
            await Task.Delay(200);
            ((IKafkaConsumer)Helper.GetConsumer("consumer")).Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));
        }

        await ProduceAsync("1", "2");

        await ConnectAndWaitUntilCaughtUpAsync(caughtUpCallback, false);

        attempts.ShouldBe(2);
        await AsyncTestingUtil.WaitAsync(() => caughtUpCallback.GetEndsCount(0) > 0);
        caughtUpCallback.GetEndsCount(0).ShouldBe(1);
    }

    // The sequence is still open: its message that precedes the end keeps waiting for the other ones, also while a later one is processed
    [Fact]
    public async Task CatchUp_ShouldComplete_WhenOpenSequenceKeepsReceivingMessagesAfterEndOfPartition()
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource otherMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource laterMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<TestEventOne>(
            false,
            caughtUpCallback,
            silverback => silverback
                .AddTransientSequenceReader<TripletSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync),
            2);

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await foreach (TestEventOne message in messages)
            {
                receivedMessages.Add(message.ContentEventOne);

                if (message.ContentEventOne == "other-3")
                    await otherMessageGate.Task.WaitAsync(CaughtUpTimeout);
                else if (message.ContentEventOne == "2")
                    await laterMessageGate.Task.WaitAsync(CaughtUpTimeout);
            }
        }

        await ProduceAsync("1");
        await ProduceToPartitionAsync(1, "other-1", "other-2", "other-3");

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        Task caughtUp = consumer.WaitUntilCaughtUpAsync();
        await consumer.Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 4 && caughtUpCallback.GetEndsCount(0) == 1);
        await ProduceAsync("2");
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Contains("2"));

        otherMessageGate.SetResult();
        await caughtUp.WaitAsync(CaughtUpTimeout);

        laterMessageGate.SetResult();
        await caughtUpCallback.WaitUntilInvokedAsync();
        caughtUpCallback.CallsCount.ShouldBe(1);
    }

    [Fact]
    public async Task CatchUp_ShouldPausePartitionAtEndAgain_WhenCaughtUpPartitionIsReplayed()
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource otherMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CaughtUpCallback caughtUpCallback = new();
        int failuresCount = 0;

        await RunHostAsync<TestEventOne>(
            true,
            caughtUpCallback,
            silverback => silverback.AddDelegateSubscriber<TestEventOne>(HandleMessageAsync),
            2);

        async Task HandleMessageAsync(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "other")
                await otherMessageGate.Task.WaitAsync(CaughtUpTimeout);

            // The last message is retried when it's replayed, although the partition is paused already
            if (receivedMessages.Count(content => content == "2") == 2 && Interlocked.Increment(ref failuresCount) == 1)
                throw new InvalidOperationException("Test");
        }

        await ProduceAsync("1", "2");
        await ProduceToPartitionAsync(1, "other");

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        await consumer.Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 3 && caughtUpCallback.GetEndsCount(0) == 1);
        await ProduceAsync("after-end");

        consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        consumer.Resume([new TopicPartition(DefaultTopicName, 0)]);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count(content => content == "2") == 3);
        await AsyncTestingUtil.WaitAsync(() => caughtUpCallback.GetEndsCount(0) == 2);
        caughtUpCallback.GetEndsCount(0).ShouldBe(2);

        otherMessageGate.SetResult();
        await consumer.WaitUntilCaughtUpAsync().WaitAsync(CaughtUpTimeout);
        await WaitUntilDisconnectedAsync(consumer);

        receivedMessages.Where(content => content != "other").ShouldBe(["1", "2", "1", "2", "2"]);
        caughtUpCallback.CallsCount.ShouldBe(1);
    }

    // The partition is paused at its end when the replay is interrupted
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatchUp_ShouldCompleteReplay_WhenItIsInterruptedWhileCallbackIsWaitingForIt(bool isStopped)
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource replayGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int replaysCount = 0;
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<TestEventOne>(
            true,
            caughtUpCallback,
            silverback => silverback.AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (receivedMessages.Count <= 2 || message.ContentEventOne != "1" || Interlocked.Increment(ref replaysCount) > 1)
                return;

            if (isStopped)
            {
                // Complete the message while the consumer is stopping
                await AsyncTestingUtil.WaitAsync(() => cancellationToken.IsCancellationRequested, CaughtUpTimeout);
                return;
            }

            await replayGate.Task.WaitAsync(CaughtUpTimeout, CancellationToken.None);
            throw new InvalidOperationException("Test");
        }

        caughtUpCallback.OnCaughtUp = async consumer =>
        {
            consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
            consumer.Resume([new TopicPartition(DefaultTopicName, 0)]);
            await AsyncTestingUtil.WaitAsync(() => replaysCount == 1);

            // Nothing tells when the client reports the end: if it does it later, the replay is interrupted before the partition is paused
            await Task.Delay(TimeSpan.FromMilliseconds(300));

            if (isStopped)
            {
                await consumer.StopAsync();
                await consumer.StartAsync();
            }
            else
            {
                replayGate.SetResult();
            }

            await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count(content => content == "2") == 2, CaughtUpTimeout);
        };

        await ProduceAsync("1", "2");
        await ConnectAndWaitUntilCaughtUpAsync(caughtUpCallback, true);

        receivedMessages.ShouldBe(isStopped ? ["1", "2", "1", "2"] : ["1", "2", "1", "1", "2"]);
        caughtUpCallback.CallsCount.ShouldBe(1);
    }

    // The partition is revoked and assigned again to the same consumer
    [Fact]
    public async Task CatchUp_ShouldCompleteReplay_WhenPartitionIsReassignedWhileCallbackIsWaitingForIt()
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource replayGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CaughtUpCallback caughtUpCallback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(
                    "consumer",
                    consumer => consumer
                        .DisconnectWhenCaughtUp()
                        .WithGroupId(DefaultGroupId)
                        .AddCallback(caughtUpCallback)
                        .CommitOffsetEach(1)
                        .AutoResetOffsetToEarliest()
                        .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (receivedMessages.Count(content => content == "2") == 2)
                await replayGate.Task.WaitAsync(CaughtUpTimeout);
        }

        caughtUpCallback.OnCaughtUp = async consumer =>
        {
            consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
            consumer.Resume([new TopicPartition(DefaultTopicName, 0)]);
            await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count(content => content == "2") == 2);

            // Nothing tells when the client reports the end or starts the rebalance, which waits for the message: if it does it later, the
            // partition is reassigned before it's paused, or once the replay is completed
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            Helper.ConsumerGroups.Single().Rebalance();
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            replayGate.SetResult();

            await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count(content => content == "3") == 2, CaughtUpTimeout);
            receivedMessages.Count(content => content == "3").ShouldBe(2);
        };

        await ProduceAsync("1", "2", "3");
        await ConnectAndWaitUntilCaughtUpAsync(caughtUpCallback, true);

        receivedMessages.Count(content => content == "3").ShouldBe(2);
        caughtUpCallback.CallsCount.ShouldBe(1);
    }

    // The partition is resumed to receive the missing chunk: the restart caused by the failure must not pause it at its end again
    [Fact]
    public async Task CatchUp_ShouldRetryMessageCompletedAfterEndOfPartition_WhenPartitionIsResumed()
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource otherMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CaughtUpCallback caughtUpCallback = new();

        await RunHostAsync<TestEventOne>(
            true,
            caughtUpCallback,
            silverback => silverback.AddDelegateSubscriber<TestEventOne>(HandleMessageAsync),
            2);

        async Task HandleMessageAsync(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "other")
                await otherMessageGate.Task.WaitAsync(CaughtUpTimeout);
            else if (receivedMessages.Count(content => content == "chunked") == 1)
                throw new InvalidOperationException("Test");
        }

        await ProduceChunkAsync("chunked", 0, 2);
        await ProduceToPartitionAsync(1, "other");

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        await consumer.Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 1 && caughtUpCallback.GetEndsCount(0) == 1);

        consumer.Resume([new TopicPartition(DefaultTopicName, 0)]);
        await ProduceChunkAsync("chunked", 1, 2);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 3);

        receivedMessages.ShouldBe(["other", "chunked", "chunked"]);

        otherMessageGate.SetResult();
        await consumer.WaitUntilCaughtUpAsync().WaitAsync(CaughtUpTimeout);
        await WaitUntilDisconnectedAsync(consumer);
        caughtUpCallback.CallsCount.ShouldBe(1);
    }

    // The missing chunk is produced once the consumer is disconnected, long after the timeout of the message elapsed: it can't be received
    // before, since the partition is paused at its end. The chunks are buffered because of the batch. After the restart the message isn't
    // consumed again until the next connection.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CatchUp_ShouldNotDiscardIncompleteMessage_WhenPartitionIsPausedForLongerThanItsTimeout(bool isBatch, bool isRestarted)
    {
        TimeSpan chunkTimeout = TimeSpan.FromMilliseconds(500);
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource otherMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CaughtUpCallback caughtUpCallback = new();

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder silverbackBuilder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                    .ManuallyConnect())
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(
                        "consumer",
                        consumer => consumer
                            .DisconnectWhenCaughtUp()
                            .WithGroupId(DefaultGroupId)
                            .AddCallback(caughtUpCallback)
                            .CommitOffsetEach(1)
                            .AutoResetOffsetToEarliest()
                            .Consume<TestEventOne>(endpoint =>
                            {
                                endpoint.ConsumeFrom(DefaultTopicName).WithChunkTimeout(chunkTimeout);

                                if (isBatch)
                                    endpoint.EnableBatchProcessing(10);
                            })));

            if (isBatch)
                silverbackBuilder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleBatchAsync);
            else
                silverbackBuilder.AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleMessageAsync);
        });

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in batch.WithCancellation(cancellationToken))
            {
                await HandleMessageAsync(message, cancellationToken);
            }
        }

        async Task HandleMessageAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "other")
                await otherMessageGate.Task.WaitAsync(cancellationToken);
        }

        await ProduceAsync("1");
        await ProduceChunkAsync("chunked", 0, 2);
        await ProduceToPartitionAsync(1, "other");

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        await consumer.Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() =>
            receivedMessages.Contains("1") && receivedMessages.Contains("other") && caughtUpCallback.GetEndsCount(0) == 1);

        if (isRestarted)
        {
            await consumer.StopAsync();
            await consumer.StartAsync();
            await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count(message => message == "other") == 2);
        }

        await Task.Delay(chunkTimeout * 2);
        otherMessageGate.SetResult();
        await WaitUntilDisconnectedAsync(consumer);

        await ProduceChunkAsync("chunked", 1, 2);
        await consumer.Client.ConnectAsync();

        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Contains("chunked"));
        receivedMessages.Count(message => message == "chunked").ShouldBe(1);
    }

    // The missing chunk can't be received while the partition is paused at its end, and the other message can't be processed as long as the
    // incomplete one is being streamed
    [Fact]
    public async Task CatchUp_ShouldReleaseSubscriber_WhenTimeoutOfIncompleteMessageElapses()
    {
        TestingCollection<byte[]> receivedContents = [];
        using SemaphoreSlim semaphore = new(1, 1);
        TaskCompletionSource incompleteMessageStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int startedCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(
                    "consumer",
                    consumer => consumer
                        .DisconnectWhenCaughtUp()
                        .WithGroupId(DefaultGroupId)
                        .CommitOffsetEach(1)
                        .AutoResetOffsetToEarliest()
                        .Consume<BinaryMessage>(endpoint => endpoint
                            .ConsumeFrom(DefaultTopicName)
                            .WithChunkTimeout(TimeSpan.FromMilliseconds(500)))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessageAsync));

        async Task HandleMessageAsync(BinaryMessage message)
        {
            byte[] firstByte = new byte[1];
            await message.Content.ShouldNotBeNull().ReadExactlyAsync(firstByte);

            if (firstByte[0] == 1)
                Interlocked.Increment(ref startedCount);
            else
                await incompleteMessageStarted.Task.WaitAsync(CaughtUpTimeout);

            (await semaphore.WaitAsync(CaughtUpTimeout)).ShouldBeTrue();

            try
            {
                incompleteMessageStarted.TrySetResult();
                receivedContents.Add([firstByte[0], .. (await message.Content.ReadAllAsync()).ShouldNotBeNull()]);
            }
            finally
            {
                semaphore.Release();
            }
        }

        await ProduceRawAsync([1, 2], HeadersHelper.GetChunkHeaders("1", 0, 2));
        await ProduceRawAsync([3, 4], HeadersHelper.GetChunkHeaders("2", 0, 1), 1);

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        await consumer.Client.ConnectAsync();
        await WaitUntilDisconnectedAsync(consumer);

        receivedContents.ShouldBe([[3, 4]]);
        startedCount.ShouldBe(1);
    }

    // The sequence is rolled back with the message that was filtered out, whose offset is committed already
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatchUp_ShouldComplete_WhenPausedPartitionWithFilteredMessageOfOpenSequenceIsRestarted(bool disconnect)
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource otherMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CaughtUpCallback caughtUpCallback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(
                    "consumer",
                    consumer =>
                    {
                        consumer
                            .WithGroupId(DefaultGroupId)
                            .AddCallback(caughtUpCallback)
                            .CommitOffsetEach(1)
                            .AutoResetOffsetToEarliest()
                            .Consume<TestEventOne>(endpoint => endpoint
                                .ConsumeFrom(DefaultTopicName)
                                .Filter(message => message?.ContentEventOne != "filtered"));

                        if (disconnect)
                            consumer.DisconnectWhenCaughtUp();
                        else
                            consumer.NotifyWhenCaughtUp();
                    }))
            .AddTransientSequenceReader<TripletSequenceReader>()
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleSequenceAsync));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in messages.WithCancellation(cancellationToken))
            {
                receivedMessages.Add(message.ContentEventOne);

                if (message.ContentEventOne == "other-3")
                    await otherMessageGate.Task.WaitAsync(cancellationToken);
            }
        }

        await ProduceAsync("filtered", "2");
        await ProduceToPartitionAsync(1, "other-1", "other-2", "other-3");

        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        await consumer.Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() =>
            receivedMessages.Contains("2") && receivedMessages.Contains("other-3") && caughtUpCallback.GetEndsCount(0) == 1);

        consumer.Pause([new TopicPartition(DefaultTopicName, 0)]);
        await consumer.StopAsync();
        await consumer.StartAsync();
        otherMessageGate.SetResult();

        await consumer.WaitUntilCaughtUpAsync().WaitAsync(CaughtUpTimeout);
        await caughtUpCallback.WaitUntilInvokedAsync();
        caughtUpCallback.CallsCount.ShouldBe(1);

        if (disconnect)
            await WaitUntilDisconnectedAsync(consumer);
    }

    private static async Task WaitUntilDisconnectedAsync(IKafkaConsumer consumer)
    {
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    private async Task RunHostAsync<TMessage>(
        bool disconnect,
        CaughtUpCallback caughtUpCallback,
        Action<SilverbackBuilder> configureSubscribers,
        int partitionsCount = 1) =>
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder silverbackBuilder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddKafka(kafka => kafka.AddCallback(caughtUpCallback))
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsCount))
                    .ManuallyConnect())
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(
                        "consumer",
                        consumer => (disconnect ? consumer.DisconnectWhenCaughtUp() : consumer.NotifyWhenCaughtUp())
                            .DisableOffsetsCommit()
                            .Consume<TMessage>(endpoint => endpoint
                                .ConsumeFromBeginning(DefaultTopicName)
                                .OnError(policy => policy.Retry(1)))));

            configureSubscribers.Invoke(silverbackBuilder);
        });

    private async Task ConnectAndWaitUntilCaughtUpAsync(CaughtUpCallback caughtUpCallback, bool disconnect)
    {
        IKafkaConsumer consumer = (IKafkaConsumer)Helper.GetConsumer("consumer");
        await consumer.Client.ConnectAsync();
        await consumer.WaitUntilCaughtUpAsync().WaitAsync(CaughtUpTimeout, TestContext.Current.CancellationToken);
        await caughtUpCallback.WaitUntilInvokedAsync();

        if (disconnect)
            await WaitUntilDisconnectedAsync(consumer);
    }

    private Task ProduceAsync(params string[] contents) => ProduceToPartitionAsync(0, contents);

    private async Task ProduceToPartitionAsync(int partition, params string[] contents)
    {
        foreach (string content in contents)
        {
            await ProduceRawAsync(
                ChunksHelper.SerializeAndSplitIntoChunks(content, 1)[0],
                HeadersHelper.GetHeaders(content, typeof(TestEventOne)),
                partition);
        }
    }

    private ValueTask ProduceChunkAsync(string content, int chunkIndex, int chunksCount) =>
        ProduceRawAsync(
            ChunksHelper.SerializeAndSplitIntoChunks(content, chunksCount)[chunkIndex],
            HeadersHelper.GetChunkHeaders(content, chunkIndex, chunksCount, typeof(TestEventOne)));

    private async ValueTask ProduceRawAsync(byte[] payload, IReadOnlyCollection<MessageHeader> headers, int partition = 0)
    {
        if (!_producers.TryGetValue(partition, out IProducer? producer))
        {
            producer = Helper.GetProducer(configuration => configuration
                .WithBootstrapServers("PLAINTEXT://e2e")
                .Produce<object>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition)));
            _producers[partition] = producer;
        }

        await producer.RawProduceAsync(payload, headers);
    }

    private sealed class CaughtUpCallback : IKafkaConsumerCaughtUpCallback, IKafkaPartitionEofCallback
    {
        private readonly int[] _endsCounts = new int[2];

        private int _callsCount;

        public int CallsCount => _callsCount;

        public Func<IKafkaConsumer, Task>? OnCaughtUp { get; set; }

        public int GetEndsCount(int partition) => _endsCounts[partition];

        public Task OnConsumerCaughtUpAsync(KafkaConsumerCaughtUpCallbackContext context)
        {
            Interlocked.Increment(ref _callsCount);

            return OnCaughtUp?.Invoke(context.Consumer) ?? Task.CompletedTask;
        }

        public Task OnEndOfTopicPartitionReachedAsync(KafkaPartitionEofCallbackContext context)
        {
            Interlocked.Increment(ref _endsCounts[context.Partition.Partition.Value]);

            return Task.CompletedTask;
        }

        public Task WaitUntilInvokedAsync() => AsyncTestingUtil.WaitAsync(() => CallsCount > 0, CaughtUpTimeout);
    }
}
