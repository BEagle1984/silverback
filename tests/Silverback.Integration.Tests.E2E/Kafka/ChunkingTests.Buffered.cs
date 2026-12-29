// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ChunkingTests
{
    private readonly Dictionary<int, IProducer> _partitionProducers = [];

    [Fact]
    public async Task Chunking_ShouldConsumeInterleavedMessages_WhenPartitionsAreProcessedTogether()
    {
        TestingCollection<string?> receivedMessages = [];

        await RunBufferingConsumerAsync(
            _ =>
            {
            },
            builder => builder.AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne)),
            consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2);

        // The same key is used in both partitions
        await ProduceChunkAsync("message one", 0, 3, key: "key");
        await WaitUntilConsumedAsync(1);
        await ProduceChunkAsync("message two", 0, 2, partition: 1, key: "key");
        await WaitUntilConsumedAsync(2);
        await ProduceChunkAsync("message one", 1, 3, key: "key");
        await WaitUntilConsumedAsync(3);
        await ProduceChunkAsync("message two", 1, 2, partition: 1, key: "key");
        await WaitUntilConsumedAsync(4);
        await ProduceChunkAsync("plain", 0, 1, partition: 1);
        await WaitUntilConsumedAsync(5);
        await ProduceChunkAsync("message one", 2, 3, key: "key");
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["message two", "plain", "message one"]);
        GetCommittedOffset(0).ShouldBe(3);
        GetCommittedOffset(1).ShouldBe(3);
    }

    [Fact]
    public async Task Chunking_ShouldConsumeInterleavedBinaryMessages_WhenPartitionsAreProcessedTogether()
    {
        TestingCollection<byte[]?> receivedContents = [];

        await RunBufferingConsumerAsync<BinaryMessage>(
            _ =>
            {
            },
            builder => builder.AddDelegateSubscriber<BinaryMessage>(HandleAsync),
            consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2);

        async Task HandleAsync(BinaryMessage message) => receivedContents.Add(await message.Content.ReadAllAsync());

        for (int i = 0; i < 3; i++)
        {
            await ProduceRawAsync([1, (byte)i], HeadersHelper.GetChunkHeaders("key", i, 3));
            await WaitUntilConsumedAsync((i * 2) + 1);
            await ProduceRawAsync([2, (byte)i], HeadersHelper.GetChunkHeaders("key", i, 3), 1);
            await WaitUntilConsumedAsync((i * 2) + 2);
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedContents.ShouldBe([[1, 0, 1, 1, 1, 2], [2, 0, 2, 1, 2, 2]]);
        GetCommittedOffset(0).ShouldBe(3);
        GetCommittedOffset(1).ShouldBe(3);
    }

    [Fact]
    public async Task Chunking_ShouldReplayIncompleteMessage_WhenMessageOfOtherPartitionProcessedTogetherIsRetried()
    {
        TestingCollection<string?> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();
        int attempts = 0;

        await RunBufferingConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Retry(1)),
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(Handle)
                .Services.AddLogging(logging => logging.AddProvider(logEventsCollector)),
            consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2);

        void Handle(TestEventOne message)
        {
            if (message.ContentEventOne == "failing" && Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("Retry!");

            receivedMessages.Add(message.ContentEventOne);
        }

        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await WaitUntilConsumedAsync(2);
        await ProduceChunkAsync("failing", 0, 1, partition: 1);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 1 && GetCommittedOffset(1) == 1);

        GetCommittedOffset(0).ShouldBe(0);

        await ProduceChunkAsync("message", 2, 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        attempts.ShouldBe(2);
        receivedMessages.ShouldBe(["failing", "message"]);
        CountIncompleteMessages(logEventsCollector).ShouldBe(0);
        GetCommittedOffset(0).ShouldBe(3);
        GetCommittedOffset(1).ShouldBe(1);
    }

    [Theory]
    [InlineData("batch")]
    [InlineData("sequence")]
    [InlineData("stream")]
    public async Task Chunking_ShouldDeliverCompleteMessages_WhenConsumedTogetherWithOtherMessages(string scenario)
    {
        TestingCollection<string?> receivedMessages = [];
        TestingCollection<int> receivedCounts = [];

        await RunBufferingConsumerAsync(
            endpoint =>
            {
                if (scenario == "batch")
                    endpoint.EnableBatchProcessing(3);
                else if (scenario == "stream")
                    endpoint.AllowStreaming();
            },
            builder =>
            {
                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleAsync);

                if (scenario == "sequence")
                    builder.AddTransientSequenceReader<TripletSequenceReader>();
            });

        async Task HandleAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            int count = 0;

            await foreach (TestEventOne message in messages)
            {
                count++;
                receivedMessages.Add(message.ContentEventOne);
            }

            receivedCounts.Add(count);
        }

        await ProduceChunkAsync("one", 0, 1);
        await ProduceChunkAsync("two", 0, 2);
        await ProduceChunkAsync("two", 1, 2);
        await ProduceChunkAsync("three", 0, 1);
        await ProduceChunkAsync("four", 0, 3);
        await ProduceChunkAsync("four", 1, 3);
        await ProduceChunkAsync("four", 2, 3);
        await ProduceChunkAsync("five", 0, 2);
        await ProduceChunkAsync("five", 1, 2);
        await ProduceChunkAsync("six", 0, 3);
        await ProduceChunkAsync("six", 1, 3);
        await ProduceChunkAsync("six", 2, 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["one", "two", "three", "four", "five", "six"]);
        receivedCounts.ShouldBe(scenario == "stream" ? [] : [3, 3]);
        GetCommittedOffset(0).ShouldBe(12);
    }

    [Fact]
    public async Task Chunking_ShouldFilterCompleteMessage_WhenConsumedInBatch()
    {
        TestingCollection<List<string?>> batches = [];

        await RunBufferingConsumerAsync(
            endpoint => endpoint
                .EnableBatchProcessing(2)
                .Filter(message => message?.ContentEventOne != "filtered"),
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch) =>
            batches.Add(await batch.Select(message => message.ContentEventOne).ToListAsync());

        await ProduceChunkAsync("one", 0, 2);
        await ProduceChunkAsync("one", 1, 2);
        await ProduceChunkAsync("filtered", 0, 2);
        await ProduceChunkAsync("filtered", 1, 2);
        await ProduceChunkAsync("two", 0, 2);
        await ProduceChunkAsync("two", 1, 2);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        batches.ShouldBe([["one", "two"]]);
        GetCommittedOffset(0).ShouldBe(6);
    }

    [Fact]
    public async Task Chunking_ShouldDeliverCompleteRawMessage_WhenConsumedInBatch()
    {
        TestingCollection<string> receivedContents = [];

        await RunBufferingConsumerAsync<RawMessage>(
            endpoint => endpoint.ConsumeRaw().EnableBatchProcessing(2),
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<RawMessage>>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<RawMessage> batch)
        {
            await foreach (RawMessage message in batch)
            {
                receivedContents.Add(Encoding.UTF8.GetString((await message.Content.ReadAllAsync())!));
            }
        }

        await ProduceRawAsync("Hello "u8.ToArray(), HeadersHelper.GetChunkHeaders("1", 0, 2));
        await ProduceRawAsync("chunks"u8.ToArray(), HeadersHelper.GetChunkHeaders("1", 1, 2));
        await ProduceRawAsync("Hello"u8.ToArray(), HeadersHelper.GetHeaders("2"));
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedContents.ShouldBe(["Hello chunks", "Hello"]);
        GetCommittedOffset(0).ShouldBe(3);
    }

    [Theory]
    [InlineData("batch")]
    [InlineData("sequence")]
    [InlineData("stream")]
    public async Task Chunking_ShouldDeliverCompleteBinaryMessages_WhenConsumedTogetherWithOtherMessages(string scenario)
    {
        TestingCollection<byte[]?> receivedContents = [];

        await RunBufferingConsumerAsync<BinaryMessage>(
            endpoint =>
            {
                if (scenario == "batch")
                    endpoint.EnableBatchProcessing(3);
                else if (scenario == "stream")
                    endpoint.AllowStreaming();
            },
            builder =>
            {
                builder.AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>>(HandleAsync);

                if (scenario == "sequence")
                    builder.AddTransientSequenceReader<TripletSequenceReader>();
            });

        // The content is read only after all the messages were received
        async Task HandleAsync(IAsyncEnumerable<BinaryMessage> messages)
        {
            List<BinaryMessage> receivedMessages = [];

            await foreach (BinaryMessage message in messages)
            {
                receivedMessages.Add(message);

                if (receivedMessages.Count < 3)
                    continue;

                foreach (BinaryMessage receivedMessage in receivedMessages)
                {
                    receivedContents.Add(await receivedMessage.Content.ReadAllAsync());
                }
            }
        }

        for (byte i = 0; i < 3; i++)
        {
            await ProduceRawAsync([i, 0], HeadersHelper.GetChunkHeaders($"{i}", 0, 2));
            await ProduceRawAsync([i, 1], HeadersHelper.GetChunkHeaders($"{i}", 1, 2));
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedContents.ShouldBe([[0, 0, 0, 1], [1, 0, 1, 1], [2, 0, 2, 1]]);
        GetCommittedOffset(0).ShouldBe(6);
    }

    [Theory]
    [InlineData("missing chunks")]
    [InlineData("failing subscriber")]
    public async Task Chunking_ShouldNotBlock_WhenBatchEndsWithChunkedBinaryMessage(string scenario)
    {
        TestingCollection<int> batches = [];
        int attempts = 0;

        await RunBufferingConsumerAsync<BinaryMessage>(
            endpoint => endpoint
                .EnableBatchProcessing(2)
                .OnError(policy => policy.Retry(2)),
            builder =>
            {
                builder.AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>>(ReadAfterCollectingAsync);

                if (scenario == "failing subscriber")
                    builder.AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>>(FailOnceAsync);
            });

        async Task ReadAfterCollectingAsync(IAsyncEnumerable<BinaryMessage> batch)
        {
            List<BinaryMessage> messages = [];

            await foreach (BinaryMessage message in batch)
            {
                messages.Add(message);
            }

            int length = 0;

            foreach (BinaryMessage message in messages)
            {
                length += (await message.Content.ReadAllAsync())!.Length;
            }

            batches.Add(length);
        }

        async Task FailOnceAsync(IAsyncEnumerable<BinaryMessage> batch)
        {
            await foreach (BinaryMessage dummy in batch)
            {
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new InvalidOperationException("Retry!");
            }
        }

        await ProduceBinaryChunkAsync("1", 0, 2);
        await ProduceBinaryChunkAsync("1", 1, 2);
        await ProduceBinaryChunkAsync("2", 0, 3);
        await ProduceBinaryChunkAsync("2", 1, 3);

        if (scenario == "missing chunks")
        {
            // The batch isn't closed until the message is complete
            await WaitUntilConsumedAsync(4);
            batches.ShouldBeEmpty();
        }

        await ProduceBinaryChunkAsync("2", 2, 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        batches[^1].ShouldBe(50);
        GetCommittedOffset(0).ShouldBe(5);
    }

    [Fact]
    public async Task Chunking_ShouldApplyErrorPoliciesOnceWithoutFailingBatch_WhenDecryptionFails()
    {
        byte[] encryptionKey = BytesUtil.GetRandomBytes(32);
        TestingCollection<List<string?>> batches = [];
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunBufferingConsumerAsync(
            endpoint => endpoint
                .EnableBatchProcessing(2)
                .DecryptUsingAes(encryptionKey)
                .OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(CollectAsync)
                .AddSingletonErrorPolicyCallback(callback));

        async Task CollectAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<string?> messages = [];

            await foreach (TestEventOne message in batch)
            {
                messages.Add(message.ContentEventOne);
            }

            batches.Add(messages);
        }

        IProducer producer = Helper.GetProducer(configuration => configuration
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint
                .ProduceTo(DefaultTopicName)
                .EnableChunking(16)
                .EncryptUsingAes(encryptionKey)));

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "one" });

        // The initialization vector followed by an incomplete block
        await ProduceRawAsync(new byte[16], HeadersHelper.GetChunkHeaders("invalid", 0, 3, typeof(TestEventOne)));
        await ProduceRawAsync(new byte[4], HeadersHelper.GetChunkHeaders("invalid", 1, 3, typeof(TestEventOne)));
        await ProduceRawAsync(new byte[1], HeadersHelper.GetChunkHeaders("invalid", 2, 3, typeof(TestEventOne)));

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "two" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        batches.ShouldBe([["one", "two"]]);
        await callback.Received(1).OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());
        callback.ReceivedCalls().Single().GetArguments()[1].ShouldBeAssignableTo<CryptographicException>();
        GetCommittedOffset(0).ShouldBe(DefaultTopic.MessagesCount);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task Chunking_ShouldCommitWholeBatch_WhenBatchFailingWithLastMessageIsSkipped(bool isChunked, int subscribersCount)
    {
        TestingCollection<string?> receivedMessages = [];

        await RunBufferingConsumerAsync(
            endpoint => endpoint
                .EnableBatchProcessing(3)
                .OnError(policy => policy.Skip()),
            builder =>
            {
                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleAsync);

                if (subscribersCount > 1)
                    builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(ReadAsync);
            });

        async Task HandleAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne message in batch)
            {
                receivedMessages.Add(message.ContentEventOne);

                if (message.ContentEventOne == "failing")
                    throw new InvalidOperationException("Skip!");
            }
        }

        static async Task ReadAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne dummy in batch)
            {
                // Just read the batch
            }
        }

        await ProduceChunkAsync("one", 0, 1);

        if (isChunked)
        {
            await ProduceChunkAsync("failing", 0, 2);
            await ProduceChunkAsync("failing", 1, 2);
        }
        else
        {
            await ProduceChunkAsync("failing", 0, 1);
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["one", "failing"]);
        GetCommittedOffset(0).ShouldBe(isChunked ? 3 : 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovePolicy_ShouldMoveChunkedMessage(bool isBuffered)
    {
        TestingCollection<string?> movedMessages = [];

        await RunBufferingConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.MoveTo("moved").ThenSkip()),
            builder => builder
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddProducer(producer => producer.Produce<TestEventThree>(
                        "moved",
                        endpoint => endpoint.ProduceTo("moved").EnableChunking(7)))
                    .AddConsumer(consumer => consumer
                        .WithGroupId("moved-group")
                        .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("moved"))))
                .AddDelegateSubscriber<IInboundEnvelope<TestEventOne>>(Handle),
            consumer =>
            {
                if (isBuffered)
                    consumer.ProcessAllPartitionsTogether();
            });

        void Handle(IInboundEnvelope<TestEventOne> envelope)
        {
            if (envelope.Endpoint.RawName == DefaultTopicName)
                throw new InvalidOperationException("Move!");

            movedMessages.Add(envelope.Message!.ContentEventOne);
        }

        byte[][] chunks = ChunksHelper.SerializeAndSplitIntoChunks("message to be moved", 3);

        for (int i = 0; i < chunks.Length; i++)
        {
            await ProduceRawAsync(
                chunks[i],
                [
                    .. HeadersHelper.GetChunkHeaders("key", i, chunks.Length, typeof(TestEventOne)),
                    new MessageHeader(KafkaMessageHeaders.FirstChunkOffset, 42)
                ]);
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        GetCommittedOffset(0).ShouldBe(3);

        // A message processed while its chunks are received can't be moved, so the next policy applies
        if (!isBuffered)
        {
            Helper.GetTopic("moved").MessagesCount.ShouldBe(0);
            return;
        }

        await AsyncTestingUtil.WaitAsync(() => movedMessages.Count == 1);
        movedMessages.ShouldBe(["message to be moved"]);

        IReadOnlyList<Message<byte[]?, byte[]?>> movedChunks = Helper.GetTopic("moved").GetAllMessages();
        movedChunks.Count.ShouldBeGreaterThan(5);
        movedChunks.Select(chunk => GetHeader(chunk, DefaultMessageHeaders.ChunkIndex))
            .ShouldBe(Enumerable.Range(0, movedChunks.Count).Select(index => $"{index}"));
        movedChunks.Select(chunk => GetHeader(chunk, KafkaMessageHeaders.FirstChunkOffset)).ShouldNotContain("42");
        GetHeader(movedChunks[0], KafkaMessageHeaders.SourceOffset).ShouldBe("0");

        static string? GetHeader(Message<byte[]?, byte[]?> message, string name) =>
            message.Headers.TryGetLastBytes(name, out byte[] value) ? Encoding.UTF8.GetString(value) : null;
    }

    [Fact]
    public async Task Chunking_ShouldSkipIncompleteBufferedMessage_WhenTimeoutElapses()
    {
        FakeTimeProvider timeProvider = new();
        TaskCompletionSource releaseTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<string?> receivedMessages = [];

        await RunBufferingConsumerAsync(
            endpoint => endpoint.WithChunkTimeout(TimeSpan.FromMinutes(1)),
            builder => builder
                .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync)
                .Services.AddSingleton<TimeProvider>(timeProvider),
            consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2);

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "slow")
                await releaseTaskCompletionSource.Task.WaitAsync(cancellationToken);
        }

        await ProduceChunkAsync("message", 0, 2);
        await WaitUntilConsumedAsync(1);
        await ProduceChunkAsync("slow", 0, 1, partition: 1);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 1);

        // The time spent processing the other partition doesn't count, nor does it while the next chunk is already waiting
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        await ProduceChunkAsync("message", 1, 2);
        releaseTaskCompletionSource.SetResult();
        await Helper.WaitUntilAllMessagesAreCommittedAsync();
        receivedMessages.ShouldBe(["slow", "message"]);

        await ProduceChunkAsync("incomplete", 0, 3);
        await ProduceChunkAsync("incomplete", 1, 3);
        await WaitUntilConsumedAsync(5);
        GetCommittedOffset(0).ShouldBe(2);

        // Advanced until elapsed, since the consumer might not be waiting yet
        await AsyncTestingUtil.WaitAsync(() =>
        {
            timeProvider.Advance(TimeSpan.FromSeconds(30));
            return GetCommittedOffset(0) == 4;
        });

        GetCommittedOffset(0).ShouldBe(4);
        await ProduceChunkAsync("incomplete", 2, 3);
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["slow", "message", "last"]);
    }

    // The incomplete chunked message is discarded because of the next one, while the older sequence is waiting to be processed again
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chunking_ShouldNotCommitDiscardedMessage_WhileFailedCustomSequenceIsRolledBack(bool processPartitionsTogether)
    {
        TestingCollection<string> sequences = [];
        TaskCompletionSource enumerating = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource chunkBuffered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource retrying = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource nextMessageHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseRetry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource failing = new();
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        int attempts = 0;

        IRetryErrorPolicyCallback callback = Substitute.For<IRetryErrorPolicyCallback>();
        callback.OnRetryingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>())
            .Returns(_ =>
            {
                retrying.TrySetResult();

                return releaseRetry.Task.WaitAsync(timeout);
            });

        await RunBufferingConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Retry(1)),
            builder => builder
                .AddTransientSequenceReader<TripletSequenceReader>()
                .AddSingletonErrorPolicyCallback(callback)
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync)
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1,
                        async (context, next, cancellationToken) =>
                        {
                            await next.Invoke(context, cancellationToken);

                            if (context.Envelope.GetKafkaOffset().Offset == 1)
                                chunkBuffered.TrySetResult();
                            else if (context.Envelope.GetKafkaOffset().Offset == 2)
                                nextMessageHandled.TrySetResult();
                        })),
            consumer =>
            {
                if (processPartitionsTogether)
                    consumer.ProcessAllPartitionsTogether();
            });

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                sequences.Add(string.Join("+", (await messages.ToListAsync()).Select(message => message.ContentEventOne)));

                return;
            }

            // Fails while it's waiting for the second message
            try
            {
                await foreach (TestEventOne dummy in messages.WithCancellation(failing.Token))
                {
                    enumerating.TrySetResult();
                }
            }
            catch (OperationCanceledException exception)
            {
                throw new InvalidOperationException("Retry!", exception);
            }
        }

        long committedOffset;

        try
        {
            await ProduceChunkAsync("A", 0, 1);
            await enumerating.Task.WaitAsync(timeout);
            await ProduceChunkAsync("incomplete", 0, 3);
            await chunkBuffered.Task.WaitAsync(timeout);
            await failing.CancelAsync();
            await retrying.Task.WaitAsync(timeout);
            await ProduceChunkAsync("B", 0, 1);
            await nextMessageHandled.Task.WaitAsync(timeout);
            committedOffset = GetCommittedOffset(0);
        }
        finally
        {
            releaseRetry.TrySetResult();
        }

        await ProduceChunkAsync("C", 0, 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        committedOffset.ShouldBe(0);
        sequences.ShouldBe(["A+B+C"]);
    }

    private static byte[] GetBinaryChunk() => [.. Enumerable.Repeat((byte)1, 10)];

    private ValueTask ProduceBinaryChunkAsync(string key, int chunkIndex, int chunksCount) =>
        ProduceRawAsync(GetBinaryChunk(), HeadersHelper.GetChunkHeaders(key, chunkIndex, chunksCount, typeof(BinaryMessage)));

    private long GetCommittedOffset(int partition) =>
        DefaultConsumerGroup.GetCommittedOffset(new TopicPartition(DefaultTopicName, partition))?.Offset.Value ?? 0;

    private async Task WaitUntilConsumedAsync(int messagesCount)
    {
        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);

        await AsyncTestingUtil.WaitAsync(() => consumer.StatusInfo.ConsumedMessagesCount >= messagesCount);
        consumer.StatusInfo.ConsumedMessagesCount.ShouldBe(messagesCount);
    }

    private Task RunBufferingConsumerAsync(
        Action<KafkaConsumerEndpointConfigurationBuilder<TestEventOne>> configureEndpoint,
        Action<SilverbackBuilder> configure,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        int partitionsCount = 1) =>
        RunBufferingConsumerAsync<TestEventOne>(configureEndpoint, configure, configureConsumer, partitionsCount);

    private async Task RunBufferingConsumerAsync<TMessage>(
        Action<KafkaConsumerEndpointConfigurationBuilder<TMessage>> configureEndpoint,
        Action<SilverbackBuilder> configure,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        int partitionsCount = 1) =>
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsCount)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer =>
                    {
                        consumer
                            .WithGroupId(DefaultGroupId)
                            .CommitOffsetEach(1)
                            .Consume<TMessage>(endpoint =>
                            {
                                endpoint.ConsumeFrom(DefaultTopicName);
                                configureEndpoint.Invoke(endpoint);
                            });

                        configureConsumer?.Invoke(consumer);
                    }));

            configure.Invoke(builder);
        });

    private ValueTask ProduceChunkAsync(string content, int chunkIndex, int chunksCount, int partition = 0, string? key = null)
    {
        MessageHeader[] headers = chunksCount == 1
            ? HeadersHelper.GetHeaders(key ?? content, typeof(TestEventOne))
            : HeadersHelper.GetChunkHeaders(key ?? content, chunkIndex, chunksCount, typeof(TestEventOne));

        return ProduceRawAsync(ChunksHelper.SerializeAndSplitIntoChunks(content, chunksCount)[chunkIndex], headers, partition);
    }

    private async ValueTask ProduceRawAsync(byte[] payload, IReadOnlyCollection<MessageHeader> headers, int partition = 0)
    {
        if (!_partitionProducers.TryGetValue(partition, out IProducer? producer))
        {
            producer = Helper.GetProducer(configuration => configuration
                .WithBootstrapServers("PLAINTEXT://e2e")
                .Produce<object>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition)));

            _partitionProducers[partition] = producer;
        }

        await producer.RawProduceAsync(payload, headers);
    }
}
