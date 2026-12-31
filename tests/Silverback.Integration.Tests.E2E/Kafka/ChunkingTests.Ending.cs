// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ChunkingTests
{
    public enum SequenceKind
    {
        Batch,

        BatchOfOne,

        CustomSequence
    }

    // When the partition is processed on its own, the reader is held back by the message being processed and by the full batch, so a chunk
    // can be received only while the sequence is pending or after its max wait time elapsed. When the partitions are processed together, the
    // chunk is received from the other partition before the messages of the sequence.
    public static TheoryData<string, SequenceKind, EndingSequenceState, bool, bool> EndingScenarios
    {
        get
        {
            (SequenceKind Kind, EndingSequenceState State, bool IsChannelShared)[] sequences =
            [
                (SequenceKind.Batch, EndingSequenceState.Pending, false),
                (SequenceKind.Batch, EndingSequenceState.CompleteByMaxWaitTime, false),
                (SequenceKind.CustomSequence, EndingSequenceState.Pending, false),
                (SequenceKind.Batch, EndingSequenceState.Pending, true),
                (SequenceKind.Batch, EndingSequenceState.LastMessageBeingProcessed, true),
                (SequenceKind.Batch, EndingSequenceState.CompleteBySize, true),
                (SequenceKind.Batch, EndingSequenceState.CompletingByMaxWaitTime, true),
                (SequenceKind.Batch, EndingSequenceState.CompleteByMaxWaitTime, true),
                (SequenceKind.BatchOfOne, EndingSequenceState.LastMessageBeingProcessed, true),
                (SequenceKind.BatchOfOne, EndingSequenceState.CompleteBySize, true),
                (SequenceKind.BatchOfOne, EndingSequenceState.CompletingByMaxWaitTime, true),
                (SequenceKind.CustomSequence, EndingSequenceState.Pending, true),
                (SequenceKind.CustomSequence, EndingSequenceState.LastMessageBeingProcessed, true),
                (SequenceKind.CustomSequence, EndingSequenceState.CompleteBySize, true)
            ];

            TheoryData<string, SequenceKind, EndingSequenceState, bool, bool> data = [];

            foreach ((SequenceKind kind, EndingSequenceState state, bool isChannelShared) in sequences)
            {
                foreach (string trigger in (string[])["stop", "disconnect", "rebalance"])
                {
                    data.Add(trigger, kind, state, isChannelShared, false);

                    // A revocation doesn't cancel the subscriber processing a message or a complete sequence
                    if (trigger != "rebalance" || state == EndingSequenceState.Pending)
                        data.Add(trigger, kind, state, isChannelShared, true);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EndingScenarios))]
    public async Task Chunking_ShouldNotWaitForMissingChunksNorCommit_WhenEndingWhileSequenceIsProcessed(
        string trigger,
        SequenceKind kind,
        EndingSequenceState state,
        bool isChannelShared,
        bool isExceptionSwallowed)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        bool hasMaxWaitTime = state is EndingSequenceState.CompletingByMaxWaitTime or EndingSequenceState.CompleteByMaxWaitTime;
        int chunksPartition = isChannelShared ? 1 : 0;

        int size = kind switch
        {
            SequenceKind.BatchOfOne => 1,
            SequenceKind.Batch when hasMaxWaitTime => 10,
            _ => 3
        };
        int messagesCount = size == 3 && state == EndingSequenceState.Pending ? 2 : Math.Min(size, 3);
        string[] messages = [.. Enumerable.Range(1, messagesCount).Select(i => $"Message {i}")];
        BlockingSequenceSubscriber subscriber = new(state, messages.Length, isExceptionSwallowed);
        int handledMessagesCount = 0;

        await RunBufferingConsumerAsync<BinaryMessage>(
            endpoint =>
            {
                if (kind != SequenceKind.CustomSequence)
                    endpoint.EnableBatchProcessing(size, hasMaxWaitTime ? TimeSpan.FromMilliseconds(300) : null);
            },
            builder =>
            {
                builder.Services.AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace));
                builder.AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>, CancellationToken>(subscriber.HandleAsync);
                builder.AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.FatalExceptionLogger - 1,
                        async (context, next, cancellationToken) =>
                        {
                            await next(context, cancellationToken);
                            Interlocked.Increment(ref handledMessagesCount);
                        }));

                if (kind == SequenceKind.CustomSequence)
                    builder.AddTransientSequenceReader<TripletSequenceReader>();
            },
            consumer =>
            {
                if (isChannelShared)
                    consumer.ProcessAllPartitionsTogether();
            },
            isChannelShared ? 2 : 1);

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

        if (isChannelShared)
        {
            await ProduceLongMessageChunkAsync(0);
            await WaitUntilHandledAsync(1);
        }

        await ProduceMessagesAsync(messages);
        await subscriber.Blocked.WaitAsync(timeout);

        if (!isChannelShared)
        {
            await ProduceLongMessageChunkAsync(0);
            await WaitUntilHandledAsync(messages.Length + 1);
        }

        if (state == EndingSequenceState.CompletingByMaxWaitTime)
        {
            await AsyncTestingUtil.WaitAsync(() => logEventsCollector.ContainsSequenceCompleting("BatchSequence"));
            logEventsCollector.ContainsSequenceCompleting("BatchSequence").ShouldBeTrue();
        }

        // The chunk timeout is 30 minutes
        if (trigger == "rebalance")
            await RebalanceAsync();
        else if (trigger == "stop")
            await consumer.StopAsync().AsTask().WaitAsync(timeout);
        else
            await consumer.Client.DisconnectAsync().AsTask().WaitAsync(timeout);

        Exception? exception = await subscriber.FirstSequenceHandled.WaitAsync(timeout);

        // A revocation waits for the subscriber without canceling its token, and the offsets of a partition being revoked are still committed.
        // With a stop, a sequence that is completing or complete is committed if the subscriber swallows the cancellation.
        bool isProcessedWhileEnding = trigger == "rebalance" && state != EndingSequenceState.Pending;
        bool isLeftWhileEnding =
            trigger != "rebalance" && isExceptionSwallowed &&
            state is not (EndingSequenceState.Pending or EndingSequenceState.LastMessageBeingProcessed);
        bool isCommittedWhileEnding = isProcessedWhileEnding || isLeftWhileEnding;

        if (isProcessedWhileEnding)
            exception.ShouldBeNull();
        else
            exception.ShouldBeAssignableTo<OperationCanceledException>();

        if (isCommittedWhileEnding)
            await AsyncTestingUtil.WaitAsync(() => GetCommittedOffset(0) > 0);

        // Nothing is committed past the first chunk, and the error policies aren't applied (they would disconnect). A subscriber that
        // leaves a batch whose max wait time elapsed can precede the tracking of the last message, unless it's also the first one. The
        // message is then consumed again.
        int committedMessagesCount = (int)GetCommittedOffset(0);
        bool canPrecedeTracking = state == EndingSequenceState.CompletingByMaxWaitTime && messages.Length > 1;
        int untrackedMessagesCount = isLeftWhileEnding && canPrecedeTracking ? 1 : 0;
        int expectedCommittedMessagesCount = isCommittedWhileEnding ? messages.Length : 0;

        // The max wait time ends the stream before marking the batch as complete: a stop in between rolls the whole batch back instead
        bool isRolledBack = isLeftWhileEnding && hasMaxWaitTime && committedMessagesCount == 0 &&
                            logEventsCollector.Count(IntegrationLogEvents.SequenceProcessingAborted.EventId) == 1;

        if (!isRolledBack)
        {
            committedMessagesCount.ShouldBeInRange(
                expectedCommittedMessagesCount - untrackedMessagesCount,
                expectedCommittedMessagesCount);
        }

        if (isChannelShared)
            GetCommittedOffset(1).ShouldBe(0);

        logEventsCollector.ContainsProcessingFatalError().ShouldBeFalse();
        logEventsCollector.Count(IntegrationLogEvents.SequenceProcessingError.EventId).ShouldBe(0);
        CountIncompleteMessages(logEventsCollector).ShouldBe(0);

        if (trigger == "stop")
            await consumer.StartAsync();
        else if (trigger == "disconnect")
            await consumer.Client.ConnectAsync();

        for (int i = 1; i < 3; i++)
        {
            await ProduceLongMessageChunkAsync(i);
        }

        // Fill the last sequence
        string[] replayedMessages = messages[committedMessagesCount..];
        int fillersCount = hasMaxWaitTime ? 0 : (size - ((replayedMessages.Length + 1) % size)) % size;
        string[] fillers = [.. Enumerable.Range(1, fillersCount).Select(i => $"Filler {i}")];
        await ProduceMessagesAsync(fillers);

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        string[] expectedMessages =
        [
            .. isProcessedWhileEnding ? messages : [],
            .. replayedMessages,
            "Long message",
            .. fillers
        ];
        subscriber.ProcessedMessages.ShouldBe(expectedMessages, ignoreOrder: true);
        GetCommittedOffset(0).ShouldBe(messages.Length + fillers.Length + (isChannelShared ? 0 : 3));

        if (isChannelShared)
            GetCommittedOffset(1).ShouldBe(3);

        ValueTask ProduceLongMessageChunkAsync(int index) => ProduceRawAsync(
            Encoding.UTF8.GetBytes("Long message").Chunk(5).ElementAt(index),
            HeadersHelper.GetChunkHeaders("long", index, 3, typeof(BinaryMessage)),
            chunksPartition);

        async Task ProduceMessagesAsync(IEnumerable<string> contents)
        {
            foreach (string content in contents)
            {
                await ProduceRawAsync(Encoding.UTF8.GetBytes(content), HeadersHelper.GetHeaders(content, typeof(BinaryMessage)));
            }
        }

        async Task WaitUntilHandledAsync(int count)
        {
            await AsyncTestingUtil.WaitAsync(() => handledMessagesCount == count);
            handledMessagesCount.ShouldBe(count);
        }

        async Task RebalanceAsync()
        {
            Task rebalance = Task.Run(DefaultConsumerGroup.Rebalance);
            await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping);
            logEventsCollector.ContainsChannelStopping().ShouldBeTrue();

            subscriber.Release();
            await rebalance.WaitAsync(timeout);

            await AsyncTestingUtil.WaitAsync(IsPartitionRevoked);
            IsPartitionRevoked().ShouldBeTrue();
        }

        bool IsPartitionRevoked() =>
            logEventsCollector.Contains(KafkaLogEvents.PartitionRevoked.EventId, $"{DefaultTopicName}[{chunksPartition}]");
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("disconnect")]
    [InlineData("rebalance")]
    public async Task Chunking_ShouldLogErrorAndNotCommit_WhenSubscriberFailsAfterEndingBeganWhileBatchIsCompleting(string trigger)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new(OnLogged);
        TestingCollection<string> receivedMessages = [];
        TaskCompletionSource messageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource endingBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int batchesCount = 0;

        await RunBufferingConsumerAsync<BinaryMessage>(
            endpoint => endpoint.EnableBatchProcessing(10, TimeSpan.FromMilliseconds(300)),
            builder =>
            {
                builder.Services.AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace));
                builder.AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>>(HandleBatchAsync);
            });

        // The failure of the subscriber also releases the reader, which aborts the batch when it exits. Hold the reader until the error is
        // logged: if it aborts the batch first, the batch is rolled back without logging the error.
        void OnLogged(LogEventsCollector collector, string message)
        {
            if (message.StartsWith("Exited processing loop of channel", StringComparison.Ordinal))
                SpinWait.SpinUntil(() => CountErrors(collector) == 1, timeout);
        }

        async Task HandleBatchAsync(IAsyncEnumerable<BinaryMessage> batch)
        {
            bool isFirstBatch = Interlocked.Increment(ref batchesCount) == 1;

            await foreach (BinaryMessage message in batch)
            {
                if (isFirstBatch)
                {
                    messageReceived.TrySetResult();
                    await endingBegan.Task.WaitAsync(timeout);
                    throw new InvalidOperationException("Failed!");
                }

                receivedMessages.Add(Encoding.UTF8.GetString((await message.Content.ReadAllAsync())!));
            }
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

        await ProduceBinaryAsync("Long mess", 0, 2);
        await ProduceBinaryAsync("age", 1, 2);
        await messageReceived.Task.WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.ContainsSequenceCompleting("BatchSequence"));
        logEventsCollector.ContainsSequenceCompleting("BatchSequence").ShouldBeTrue();

        Task ending = trigger switch
        {
            "stop" => consumer.StopAsync().AsTask(),
            "disconnect" => consumer.Client.DisconnectAsync().AsTask(),
            _ => Task.Run(DefaultConsumerGroup.Rebalance)
        };
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping);
        logEventsCollector.ContainsChannelStopping().ShouldBeTrue();

        endingBegan.SetResult();
        await ending.WaitAsync(timeout);

        await AsyncTestingUtil.WaitAsync(() => CountErrors(logEventsCollector) == 1);
        CountErrors(logEventsCollector).ShouldBe(1);

        if (trigger == "rebalance")
        {
            // The failure disconnects the client only if the batch is marked as complete before the reader is done with the message.
            // Otherwise it's ignored, since the partition was revoked, and the message is consumed again right away.
            await AsyncTestingUtil.WaitAsync(IsDisconnectedOrConsumingAgain);
            IsDisconnectedOrConsumingAgain().ShouldBeTrue();
        }
        else
        {
            GetCommittedOffset(0).ShouldBe(0);
        }

        if (trigger == "stop")
            await consumer.StartAsync();
        else if (consumer.Client.Status == ClientStatus.Disconnected)
            await consumer.Client.ConnectAsync();

        // The message is received again only if the failed batch wasn't committed
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["Long message"]);
        GetCommittedOffset(0).ShouldBe(2);

        ValueTask ProduceBinaryAsync(string content, int index, int count) =>
            ProduceRawAsync(Encoding.UTF8.GetBytes(content), HeadersHelper.GetChunkHeaders("long", index, count, typeof(BinaryMessage)));

        bool IsDisconnectedOrConsumingAgain() => consumer.Client.Status == ClientStatus.Disconnected || receivedMessages.Count > 0;

        static int CountErrors(LogEventsCollector collector) =>
            collector.Count(IntegrationLogEvents.SequenceProcessingError.EventId, exception => exception?.Message == "Failed!");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chunking_ShouldConsumeInterleavedBinaryMessagesInBatches_WhenPartitionsProcessedTogether(bool isReadWhileEnumerating)
    {
        TestingCollection<string> batches = [];

        await RunBufferingConsumerAsync<BinaryMessage>(
            endpoint => endpoint.EnableBatchProcessing(2),
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>>(HandleBatchAsync),
            consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2);

        async Task HandleBatchAsync(IAsyncEnumerable<BinaryMessage> batch)
        {
            List<BinaryMessage> messages = [];
            List<string> contents = [];

            await foreach (BinaryMessage message in batch)
            {
                if (isReadWhileEnumerating)
                    contents.Add(await ReadAsync(message));
                else
                    messages.Add(message);
            }

            foreach (BinaryMessage message in messages)
            {
                contents.Add(await ReadAsync(message));
            }

            batches.Add(string.Join(",", contents));
        }

        int chunksCount = 0;

        for (int batchIndex = 0; batchIndex < 2; batchIndex++)
        {
            for (int chunkIndex = 0; chunkIndex < 3; chunkIndex++)
            {
                await ProduceBinaryAsync(chunkIndex, 0);
                await ProduceBinaryAsync(chunkIndex, 1);
            }
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        batches.ShouldBe(["0;2;4;,1;3;5;", "6;8;10;,7;9;11;"]);
        GetCommittedOffset(0).ShouldBe(6);
        GetCommittedOffset(1).ShouldBe(6);

        async Task ProduceBinaryAsync(int chunkIndex, int partition)
        {
            await ProduceRawAsync(
                Encoding.UTF8.GetBytes($"{chunksCount++};"),
                HeadersHelper.GetChunkHeaders("key", chunkIndex, 3, typeof(BinaryMessage)),
                partition);
            await WaitUntilConsumedAsync(chunksCount);
        }

        static async Task<string> ReadAsync(BinaryMessage message) => Encoding.UTF8.GetString((await message.Content.ReadAllAsync())!);
    }
}
