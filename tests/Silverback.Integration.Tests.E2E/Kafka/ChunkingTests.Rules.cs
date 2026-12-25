// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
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
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

// The same rules apply whether the chunked messages are processed while their chunks are received or collected in memory
public partial class ChunkingTests
{
    // Between the transaction handler and the sequencer that recognizes the chunks
    private const int BeforeRawSequencerSortIndex = BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 50;

    public enum ChunksProcessing
    {
        Incremental,

        Batch,

        Stream,

        SharedChannel
    }

    public static TheoryData<ChunksProcessing> AllChunksProcessing => [.. Enum.GetValues<ChunksProcessing>()];

    public static TheoryData<ChunksProcessing, string> IncompleteMessageScenarios =>
        Combine("message", "message made of single chunk", "chunked message", "chunked message with same key", "gap");

    // The streaming requires the consumer to stop when the processing fails
    public static TheoryData<ChunksProcessing> ChunksProcessingWithErrorPolicies =>
        [ChunksProcessing.Incremental, ChunksProcessing.Batch, ChunksProcessing.SharedChannel];

    [Theory]
    [MemberData(nameof(IncompleteMessageScenarios))]
    public async Task Chunking_ShouldSkipIncompleteMessageWithoutApplyingErrorPolicies(ChunksProcessing processing, string nextMessage)
    {
        TestingCollection<string?> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            processing,
            receivedMessages,
            endpoint =>
            {
                if (processing != ChunksProcessing.Stream)
                    endpoint.OnError(policy => policy.Skip());
            },
            builder => builder.AddSingletonErrorPolicyCallback(callback),
            logEventsCollector);

        await ProduceChunkAsync("incomplete", 0, 5, key: "same");
        await ProduceChunkAsync("incomplete", 1, 5, key: "same");

        switch (nextMessage)
        {
            case "message":
                await ProduceChunkAsync("complete", 0, 1);
                break;
            case "message made of single chunk":
                await ProduceRawAsync(
                    ChunksHelper.SerializeAndSplitIntoChunks("complete", 1)[0],
                    HeadersHelper.GetChunkHeaders("same", 0, 1, typeof(TestEventOne)));
                break;
            case "gap":
                await ProduceChunkAsync("incomplete", 3, 5, key: "same");
                await ProduceChunkAsync("incomplete", 4, 5, key: "same");
                await ProduceChunkAsync("complete", 0, 1);
                break;
            default:
                string key = nextMessage == "chunked message" ? "other" : "same";
                await ProduceChunkAsync("complete", 0, 2, key: key);
                await ProduceChunkAsync("complete", 1, 2, key: key);
                break;
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["complete"]);
        callback.ReceivedCalls().ShouldBeEmpty();
        CountIncompleteMessages(logEventsCollector).ShouldBe(1);
        GetCommittedOffset(0).ShouldBe(DefaultTopic.MessagesCount);
    }

    [Theory]
    [MemberData(nameof(AllChunksProcessing))]
    public async Task Chunking_ShouldSkipOnlyStrayChunks(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            processing,
            receivedMessages,
            endpoint =>
            {
                if (processing != ChunksProcessing.Stream)
                    endpoint.OnError(policy => policy.Skip());
            },
            builder => builder.AddSingletonErrorPolicyCallback(callback),
            logEventsCollector);

        // Orphan chunk and negative index marked as last
        await ProduceChunkAsync("orphan", 2, 4);
        await ProduceRawAsync("{}"u8.ToArray(), HeadersHelper.GetChunkHeaders("orphan", -1, true, typeof(TestEventOne)));
        await WaitUntilConsumedAsync(2);

        await ProduceChunkAsync("message", 0, 4);
        await ProduceChunkAsync("message", 1, 4);
        await ProduceChunkAsync("message", 2, 4);

        // Earlier chunk, negative index (also marked as last, or with another key) and repeated chunk
        await ProduceChunkAsync("message", 1, 4);
        await ProduceRawAsync([1], HeadersHelper.GetChunkHeaders("other", -1, 4, typeof(TestEventOne)));
        await ProduceRawAsync([1], HeadersHelper.GetChunkHeaders("other", -1, true, typeof(TestEventOne)));
        await ProduceRawAsync([1], HeadersHelper.GetChunkHeaders("message", -1, 4, typeof(TestEventOne)));
        await ProduceRawAsync([1], HeadersHelper.GetChunkHeaders("message", -1, true, typeof(TestEventOne)));
        await ProduceChunkAsync("message", 2, 4);
        await WaitUntilConsumedAsync(11);

        receivedMessages.ShouldBeEmpty();
        GetCommittedOffset(0).ShouldBeLessThanOrEqualTo(2);

        // The last chunk is received twice
        await ProduceChunkAsync("message", 3, 4);
        await ProduceChunkAsync("message", 3, 4);
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["message", "last"]);
        callback.ReceivedCalls().ShouldBeEmpty();
        CountIncompleteMessages(logEventsCollector).ShouldBe(0);
        logEventsCollector.Count(IntegrationLogEvents.StrayChunkSkipped.EventId).ShouldBeGreaterThanOrEqualTo(6);
        GetCommittedOffset(0).ShouldBe(14);
    }

    [Theory]
    [MemberData(nameof(AllChunksProcessing))]
    public async Task Chunking_ShouldLogStrayChunks_WhenFirstChunkIsMissingAfterCompleteMessageWithSameKey(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();
        await RunConsumerAsync(processing, receivedMessages, logEventsCollector: logEventsCollector);

        await ProduceChunkAsync("message", 0, 2);
        await ProduceChunkAsync("message", 1, 2);
        await ProduceChunkAsync("message", 1, 3);
        await ProduceChunkAsync("message", 2, 3);
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["message", "last"]);
        logEventsCollector.Count(IntegrationLogEvents.StrayChunkSkipped.EventId).ShouldBe(2);
        GetCommittedOffset(0).ShouldBe(5);
    }

    [Theory]
    [InlineData(ChunksProcessing.Incremental, "skip")]
    [InlineData(ChunksProcessing.Incremental, "move")]
    [InlineData(ChunksProcessing.Batch, "skip")]
    [InlineData(ChunksProcessing.Batch, "move")]
    [InlineData(ChunksProcessing.SharedChannel, "skip")]
    [InlineData(ChunksProcessing.SharedChannel, "move")]
    public async Task Chunking_ShouldSkipIncompleteMessage_WhenChunkFailingBeforeBeingRecognizedIsSkipped(
        ChunksProcessing processing,
        string policyName)
    {
        TestingCollection<string?> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            processing,
            receivedMessages,
            endpoint =>
            {
                if (policyName == "skip")
                    endpoint.OnError(policy => policy.Skip());
                else
                    endpoint.OnError(policy => policy.MoveTo("moved"));
            },
            builder => builder.AddSingletonBrokerBehavior(CreateFailingChunkBehavior(1, 1)),
            logEventsCollector);

        // The failed chunk is produced again, but the message was skipped already
        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await ProduceChunkAsync("message", 1, 3);
        await ProduceChunkAsync("message", 2, 3);
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["last"]);
        CountIncompleteMessages(logEventsCollector).ShouldBe(1);
        GetCommittedOffset(0).ShouldBe(5);
        Helper.GetTopic("moved").MessagesCount.ShouldBe(policyName == "move" ? 1 : 0);
    }

    [Theory]
    [MemberData(nameof(ChunksProcessingWithErrorPolicies))]
    public async Task Chunking_ShouldReplayMessageFromFirstChunk_WhenChunkFailingBeforeBeingRecognizedIsRetried(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];
        TestingCollection<int?> handledChunks = [];

        await RunConsumerAsync(
            processing,
            receivedMessages,
            endpoint => endpoint.OnError(policy => policy.Retry(3)),
            builder => builder
                .AddSingletonBrokerBehavior(CreateFailingChunkBehavior(1, 2))
                .AddSingletonBrokerBehavior(CreateChunksTracker(handledChunks)));

        await ProduceChunkAsync("first", 0, 1);
        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await ProduceChunkAsync("message", 2, 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["first", "message"]);
        handledChunks.ShouldBe([null, 0, 1, 0, 1, 0, 1, 2]);
        GetCommittedOffset(0).ShouldBe(4);
    }

    [Theory]
    [InlineData(ChunksProcessing.Incremental, false)]
    [InlineData(ChunksProcessing.Incremental, true)]
    [InlineData(ChunksProcessing.Batch, false)]
    [InlineData(ChunksProcessing.Batch, true)]
    [InlineData(ChunksProcessing.Stream, false)]
    [InlineData(ChunksProcessing.Stream, true)]
    [InlineData(ChunksProcessing.SharedChannel, false)]
    [InlineData(ChunksProcessing.SharedChannel, true)]
    public async Task Chunking_ShouldReplayIncompleteMessageFromFirstChunk_WhenConsumerIsStopped(
        ChunksProcessing processing,
        bool isDisconnecting)
    {
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(processing, receivedMessages);

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);

        await ProduceChunkAsync("first", 0, 1);
        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await WaitUntilConsumedAsync(3);
        await AsyncTestingUtil.WaitAsync(() => GetCommittedOffset(0) == 1);

        if (isDisconnecting)
        {
            await consumer.Client.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            GetCommittedOffset(0).ShouldBe(1);
            await consumer.Client.ConnectAsync();
            await Helper.WaitUntilConnectedAsync();
        }
        else
        {
            await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            GetCommittedOffset(0).ShouldBe(1);
            await consumer.StartAsync();
        }

        await ProduceChunkAsync("message", 2, 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["first", "message"]);
        GetCommittedOffset(0).ShouldBe(4);
    }

    [Theory]
    [MemberData(nameof(AllChunksProcessing))]
    public async Task Chunking_ShouldNotKeepChunksOfIncompleteMessage_WhenConsumerIsStoppedAndStarted(ChunksProcessing processing)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TestingCollection<string?> receivedMessages = [];
        TestingCollection<int?> handledChunks = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            processing,
            receivedMessages,
            configure: builder =>
            {
                builder.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace));
                builder.AddSingletonBrokerBehavior(CreateChunksTracker(handledChunks));
            },
            logEventsCollector: logEventsCollector);

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);

        await ProduceChunkAsync("first", 0, 1);
        await ProduceChunkAsync("message", 0, 4);
        await ProduceChunkAsync("message", 1, 4);
        await AsyncTestingUtil.WaitAsync(() => handledChunks.Count >= 3 && GetCommittedOffset(0) == 1, timeout);
        handledChunks.ShouldBe([null, 0, 1]);

        await consumer.StopAsync().AsTask().WaitAsync(timeout);
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        await consumer.StartAsync().AsTask().WaitAsync(timeout);

        // The chunks consumed before the stop are read again, even if the message can't be completed yet
        await AsyncTestingUtil.WaitAsync(() => handledChunks.Count >= 5, timeout);
        await ProduceChunkAsync("message", 2, 4);
        await AsyncTestingUtil.WaitAsync(() => handledChunks.Count >= 6, timeout);

        handledChunks.ShouldBe([null, 0, 1, 0, 1, 2]);
        receivedMessages.ShouldBe(["first"]);
        logEventsCollector.GetStoredKafkaOffsets().ShouldBe([1]);
        GetCommittedOffset(0).ShouldBe(1);

        await ProduceChunkAsync("message", 3, 4);
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        handledChunks.ShouldBe([null, 0, 1, 0, 1, 2, 3]);
        receivedMessages.ShouldBe(["first", "message"]);
        logEventsCollector.GetStoredKafkaOffsets().ShouldBe([1, 5]);
        GetCommittedOffset(0).ShouldBe(5);

        // Nothing is left of the chunks consumed before the stop, or they would be skipped when the first one is read again
        CountIncompleteMessages(logEventsCollector).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(AllChunksProcessing))]
    public async Task Chunking_ShouldReplayIncompleteMessageFromFirstChunk_WhenPartitionIsRevoked(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(processing, receivedMessages, logEventsCollector: logEventsCollector);

        await ProduceChunkAsync("first", 0, 1);
        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await WaitUntilConsumedAsync(3);
        await AsyncTestingUtil.WaitAsync(() => GetCommittedOffset(0) == 1);

        // The rebalance is only scheduled when the method returns
        DefaultConsumerGroup.Rebalance();
        await AsyncTestingUtil.WaitAsync(IsPartitionRevoked);

        IsPartitionRevoked().ShouldBeTrue();
        GetCommittedOffset(0).ShouldBe(1);

        await ProduceChunkAsync("message", 2, 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["first", "message"]);
        CountIncompleteMessages(logEventsCollector).ShouldBe(0);
        GetCommittedOffset(0).ShouldBe(4);

        bool IsPartitionRevoked() => logEventsCollector.Contains(KafkaLogEvents.PartitionRevoked.EventId, $"{DefaultTopicName}[0]");
    }

    [Theory]
    [MemberData(nameof(AllChunksProcessing))]
    public async Task Chunking_ShouldMatchChunksByKeyAsReceived(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(processing, receivedMessages, logEventsCollector: logEventsCollector);

        // Only the Kafka key matters, not the other headers identifying the message
        await ProduceWithKeyAsync("matching", 0, "key", "id-1");
        await ProduceWithKeyAsync("matching", 1, "key", "id-2");
        await ProduceWithKeyAsync("not matching", 0, "key-1", "id");
        await ProduceWithKeyAsync("not matching", 1, "key-2", "id");

        // The missing key matches only another missing key
        await ProduceWithKeyAsync("without key", 0, null, "id-1");
        await ProduceWithKeyAsync("without key", 1, null, "id-2");
        await ProduceWithKeyAsync("not matching", 0, null, "id");
        await ProduceWithKeyAsync("not matching", 1, "key-3", "id");
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["matching", "without key", "last"]);
        CountIncompleteMessages(logEventsCollector).ShouldBe(2);

        ValueTask ProduceWithKeyAsync(string content, int chunkIndex, string? key, string messageId) =>
            ProduceRawAsync(
                ChunksHelper.SerializeAndSplitIntoChunks(content, 2)[chunkIndex],
                [
                    .. HeadersHelper.GetChunkHeaders(key ?? "", chunkIndex, 2, typeof(TestEventOne)),
                    new MessageHeader("x-message-id", messageId)
                ]);
    }

    // A behavior that never passes the message on
    [Theory]
    [InlineData(ChunksProcessing.Batch)]
    [InlineData(ChunksProcessing.Stream)]
    [InlineData(ChunksProcessing.SharedChannel)]
    public async Task Chunking_ShouldNotCommitPastIncompleteMessage_WhenNextMessageIsDropped(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource droppedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunConsumerAsync(
            processing,
            receivedMessages,
            configure: builder => builder
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1,
                        async (context, next, cancellationToken) =>
                        {
                            await next(context, cancellationToken);

                            if (IsDropped(context))
                                droppedTaskCompletionSource.TrySetResult();
                        }))
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BeforeRawSequencerSortIndex,
                        (context, next, cancellationToken) =>
                            IsDropped(context) ? ValueTask.CompletedTask : next(context, cancellationToken))));

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);

        await ProduceChunkAsync("message", 0, 2);
        await ProduceChunkAsync("dropped", 0, 1);

        // Otherwise the commit could be refused because of the stop
        await droppedTaskCompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        GetCommittedOffset(0).ShouldBe(0);

        await consumer.StartAsync();
        await ProduceChunkAsync("message", 1, 2);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["message"]);
        GetCommittedOffset(0).ShouldBe(3);

        static bool IsDropped(ConsumerPipelineContext context) =>
            context.Envelope.Headers.GetValue(KafkaMessageHeaders.MessageKey) == "dropped";
    }

    // As when a storage transaction fails to be rolled back
    [Theory]
    [MemberData(nameof(ChunksProcessingWithErrorPolicies))]
    public async Task Chunking_ShouldReplayMessageFromFirstChunk_WhenAbortingIncompleteMessageFails(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];
        bool isFailing = true;

        await RunConsumerAsync(
            processing,
            receivedMessages,
            endpoint => endpoint.OnError(policy => policy.Retry(3)),
            builder => builder
                .AddSingletonBrokerBehavior(CreateFailingChunkBehavior(1, 1))
                .AddSingletonBrokerBehavior(CreateFirstChunkBehavior(context =>
                    context.TransactionManager.Aborting.AddHandler(_ =>
                        Interlocked.Exchange(ref isFailing, false)
                            ? throw new InvalidOperationException("Rollback failed!")
                            : ValueTask.CompletedTask))));

        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await ProduceChunkAsync("message", 2, 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        isFailing.ShouldBeFalse();
        receivedMessages.ShouldBe(["message"]);
        GetCommittedOffset(0).ShouldBe(3);
    }

    [Theory]
    [MemberData(nameof(AllChunksProcessing))]
    public async Task Chunking_ShouldGoOn_WhenSkippingIncompleteMessageFails(ChunksProcessing processing)
    {
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            processing,
            receivedMessages,
            configure: builder => builder.AddSingletonBrokerBehavior(CreateFirstChunkBehavior(context =>
                context.TransactionManager.Aborting.AddHandler(_ => throw new InvalidOperationException("Failed!")))));

        await ProduceChunkAsync("incomplete", 0, 3);
        await ProduceChunkAsync("next", 0, 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["next"]);
        GetCommittedOffset(0).ShouldBe(2);
        Helper.GetConsumerForEndpoint(DefaultTopicName).StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    private static TheoryData<ChunksProcessing, string> Combine(params string[] scenarios)
    {
        TheoryData<ChunksProcessing, string> data = [];

        foreach (ChunksProcessing processing in Enum.GetValues<ChunksProcessing>())
        {
            foreach (string scenario in scenarios)
            {
                data.Add(processing, scenario);
            }
        }

        return data;
    }

    private static int CountIncompleteMessages(LogEventsCollector logEventsCollector) =>
        logEventsCollector.Count(IntegrationLogEvents.IncompleteChunkedMessageSkipped.EventId) +
        logEventsCollector.Count(IntegrationLogEvents.IncompleteSequenceAborted.EventId);

    private static ISkipMessageErrorPolicyCallback CreateSkipCallback()
    {
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback>();
        callback.OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>()).Returns(Task.CompletedTask);
        return callback;
    }

    private static DelegateConsumerBehavior CreateFailingChunkBehavior(int chunkIndex, int failuresCount)
    {
        int attempts = 0;

        return new DelegateConsumerBehavior(
            BeforeRawSequencerSortIndex,
            (context, next, cancellationToken) =>
                context.Envelope.Headers.GetValue<int>(DefaultMessageHeaders.ChunkIndex) == chunkIndex &&
                Interlocked.Increment(ref attempts) <= failuresCount
                    ? throw new InvalidOperationException("Failed!")
                    : next(context, cancellationToken));
    }

    private static DelegateConsumerBehavior CreateChunksTracker(TestingCollection<int?> handledChunks) =>
        new(
            BeforeRawSequencerSortIndex - 1,
            (context, next, cancellationToken) =>
            {
                handledChunks.Add(context.Envelope.Headers.GetValue<int>(DefaultMessageHeaders.ChunkIndex));
                return next(context, cancellationToken);
            });

    private static DelegateConsumerBehavior CreateFirstChunkBehavior(Action<ConsumerPipelineContext> action) =>
        new(
            BeforeRawSequencerSortIndex - 1,
            (context, next, cancellationToken) =>
            {
                if (context.Envelope.Headers.GetValue<int>(DefaultMessageHeaders.ChunkIndex) == 0)
                    action.Invoke(context);

                return next(context, cancellationToken);
            });

    private Task RunConsumerAsync(
        ChunksProcessing processing,
        TestingCollection<string?> receivedMessages,
        Action<KafkaConsumerEndpointConfigurationBuilder<TestEventOne>>? configureEndpoint = null,
        Action<SilverbackBuilder>? configure = null,
        LogEventsCollector? logEventsCollector = null)
    {
        return RunBufferingConsumerAsync(
            endpoint =>
            {
                if (processing == ChunksProcessing.Batch)
                    endpoint.EnableBatchProcessing(1);
                else if (processing == ChunksProcessing.Stream)
                    endpoint.AllowStreaming();

                configureEndpoint?.Invoke(endpoint);
            },
            builder =>
            {
                if (logEventsCollector != null)
                    builder.Services.AddLogging(logging => logging.AddProvider(logEventsCollector));

                builder.AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddProducer(producer => producer.Produce<TestEventThree>("moved", endpoint => endpoint.ProduceTo("moved"))));

                if (processing is ChunksProcessing.Batch or ChunksProcessing.Stream)
                    builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleAllAsync);
                else
                    builder.AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne));

                configure?.Invoke(builder);
            },
            consumer =>
            {
                if (processing == ChunksProcessing.SharedChannel)
                    consumer.ProcessAllPartitionsTogether();
            });

        async Task HandleAllAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await foreach (TestEventOne message in messages)
            {
                receivedMessages.Add(message.ContentEventOne);
            }
        }
    }
}
