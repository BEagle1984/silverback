// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

// The committed offset never passes a message that isn't processed yet, and no message holds it back without a reason
public class CommittedOffsetsTests : KafkaTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly Dictionary<TopicPartition, IProducer> _producers = [];

    public CommittedOffsetsTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    private IConsumer Consumer => Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

    [Fact]
    public async Task Commit_ShouldNeverPassUnprocessedMessage_WhenProcessingSequencesAndSingleMessages()
    {
        const int messagesCount = 60;
        string[] topics = ["single", "batch", "stream", "chunked"];
        ConcurrentDictionary<TopicPartitionOffset, bool> processed = new();
        ConcurrentDictionary<string, bool> failed = new();
        UnprocessedOffsetsCallback callback = new(processed);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback(callback)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("single", "chunked").OnError(policy => policy.Retry(5)))
                    .Consume<TestEventTwo>(endpoint => endpoint
                        .ConsumeFrom("batch")
                        .EnableBatchProcessing(4, TimeSpan.FromMilliseconds(50))
                        .OnError(policy => policy.Retry(5)))
                    .Consume<TestEventThree>(endpoint => endpoint.ConsumeFrom("stream").AllowStreaming())))
            .AddDelegateSubscriber<IInboundEnvelope<TestEventOne>>(HandleSingleAsync)
            .AddDelegateSubscriber<IAsyncEnumerable<IInboundEnvelope<TestEventTwo>>>(HandleBatchAsync)
            .AddDelegateSubscriber<IAsyncEnumerable<IInboundEnvelope<TestEventThree>>>(HandleStreamAsync));

        async Task HandleSingleAsync(IInboundEnvelope<TestEventOne> envelope)
        {
            await Task.Yield();
            FailOnce(envelope, 7);
            SetProcessed(envelope);
        }

        async Task HandleBatchAsync(IAsyncEnumerable<IInboundEnvelope<TestEventTwo>> batch)
        {
            List<IInboundEnvelope> envelopes = [];

            await foreach (IInboundEnvelope<TestEventTwo> envelope in batch)
            {
                envelopes.Add(envelope);
                FailOnce(envelope, 11);
            }

            envelopes.ForEach(SetProcessed);
        }

        async Task HandleStreamAsync(IAsyncEnumerable<IInboundEnvelope<TestEventThree>> stream)
        {
            await foreach (IInboundEnvelope<TestEventThree> envelope in stream)
            {
                await Task.Yield();
                SetProcessed(envelope);
            }
        }

        void FailOnce(IInboundEnvelope envelope, int interval)
        {
            KafkaOffset offset = envelope.GetKafkaOffset();

            if (offset.Offset % interval == interval - 1 && failed.TryAdd($"{offset.TopicPartition}@{offset.Offset}", true))
                throw new InvalidOperationException("Retry!");
        }

        void SetProcessed(IInboundEnvelope envelope)
        {
            KafkaOffset offset = envelope.GetKafkaOffset();
            processed[new TopicPartitionOffset(offset.TopicPartition, offset.Offset)] = true;

            // The envelope has the offset of the first of the two chunks
            if (offset.TopicPartition.Topic == "chunked")
                processed[new TopicPartitionOffset(offset.TopicPartition, offset.Offset + 1)] = true;
        }

        for (int i = 0; i < messagesCount; i++)
        {
            string content = i.ToString(CultureInfo.InvariantCulture);
            int partition = i % 2;
            await ProduceAsync(new TestEventOne { ContentEventOne = content }, partition, "single");
            await ProduceAsync(new TestEventTwo { ContentEventTwo = content }, partition, "batch");
            await ProduceAsync(new TestEventThree { ContentEventThree = content }, partition, "stream");
            await ProduceChunkedAsync(new TestEventOne { ContentEventOne = content }, partition, "chunked");

            if (i == messagesCount / 2)
                DefaultConsumerGroup.Rebalance();
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync(TimeSpan.FromSeconds(30));

        callback.Violations.ShouldBeEmpty();
        topics.Select(DefaultConsumerGroup.GetCommittedOffsetsCount)
            .ShouldBe([messagesCount, messagesCount, messagesCount, messagesCount * 2]);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("committing")]
    public async Task CustomSequence_ShouldBeConsumedAgain_WhenOtherMessageIsProcessedMeanwhile(string sequenceState)
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource sequenceRead = CreateSignal();
        TaskCompletionSource committing = CreateSignal();
        TaskCompletionSource fail = CreateSignal();
        TaskCompletionSource otherCommitted = CreateSignal();
        using CancellationTokenSource endSequence = new();

        await RunConsumerAsync(
            builder => builder
                .AddTransientSequenceReader<TestEventOneSequenceReader>()
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1,
                        (context, next, cancellationToken) =>
                        {
                            if (context.Envelope is IInboundEnvelope<TestEventOne> && !fail.Task.IsCompleted)
                                context.TransactionManager.Committing.AddHandler(FailCommitAsync);

                            return next(context, cancellationToken);
                        }))
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync)
                .AddDelegateSubscriber<TestEventTwo>(HandleOther)
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1,
                        async (context, next, cancellationToken) =>
                        {
                            await next.Invoke(context, cancellationToken);

                            if (received.Count == 2)
                                sequenceRead.TrySetResult();

                            if (received.Contains("other"))
                                otherCommitted.TrySetResult();
                        })));

        void HandleOther(TestEventTwo message) => received.Add(message.ContentEventTwo);

        async ValueTask FailCommitAsync(ConsumerPipelineContext context)
        {
            committing.TrySetResult();
            await fail.Task.WaitAsync(Timeout);
            throw new InvalidOperationException("The database commit failed.");
        }

        // The subscriber can also stop waiting for the rest of the sequence, which is then committed without breaking it
        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            try
            {
                // Not when it's consumed again
                CancellationToken cancellationToken = endSequence.IsCancellationRequested ? CancellationToken.None : endSequence.Token;

                await foreach (TestEventOne message in messages.WithCancellation(cancellationToken))
                {
                    received.Add(message.ContentEventOne);
                }
            }
            catch (OperationCanceledException) when (endSequence.IsCancellationRequested)
            {
            }
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "one" });
        await ProduceAsync(new TestEventOne { ContentEventOne = "two" });

        // Ending the sequence while its last message is still in the pipeline would block the partition until the commit completes
        await sequenceRead.Task.WaitAsync(Timeout);

        if (sequenceState == "committing")
        {
            await endSequence.CancelAsync();
            await committing.Task.WaitAsync(Timeout);
            await ProduceAsync(new TestEventTwo { ContentEventTwo = "other" });
        }
        else
        {
            // Unlike the other messages, a chunked one doesn't break the sequence
            await ProduceChunkedAsync(new TestEventTwo { ContentEventTwo = "other" });
        }

        await otherCommitted.Task.WaitAsync(Timeout);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        fail.SetResult();

        if (sequenceState == "committing")
            await AsyncTestingUtil.WaitAsync(() => Consumer.Client.Status == ClientStatus.Disconnected);

        await Consumer.Client.DisconnectAsync();
        await Consumer.Client.ConnectAsync();
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 6);

        received.ShouldBe(["one", "two", "other", "one", "two", "other"]);
    }

    [Fact]
    public async Task CustomSequence_ShouldBeConsumedAgain_WhenNewerSequenceIsCompletedMeanwhile()
    {
        TestingCollection<string> sequences = [];

        await RunConsumerAsync(builder => builder
            .AddTransientSequenceReader<InterleavedSequenceReader>()
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages) =>
            sequences.Add(string.Join("+", (await messages.ToListAsync()).Select(message => message.ContentEventOne)));

        foreach (string content in new[] { "A1", "B1", "B2", "B3" })
        {
            await ProduceAsync(new TestEventOne { ContentEventOne = content });
        }

        await AsyncTestingUtil.WaitAsync(() => sequences.Count == 1);
        sequences.ShouldBe(["B1+B2+B3"]);

        await Consumer.Client.DisconnectAsync();
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        await Consumer.Client.ConnectAsync();
        await ProduceAsync(new TestEventOne { ContentEventOne = "A2" });
        await ProduceAsync(new TestEventOne { ContentEventOne = "A3" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        sequences.ShouldBe(["B1+B2+B3", "B1+B2+B3", "A1+A2+A3"]);
    }

    // The messages of the other sequences would otherwise remain unread, and those sequences time out
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomSequence_ShouldReceiveItsMessages_WhenSequenceWithSameIdIsStillProcessed(bool isFailing)
    {
        TestingCollection<string> sequences = [];
        TaskCompletionSource processing = CreateSignal();
        TaskCompletionSource processed = CreateSignal();

        await RunConsumerAsync(
            builder => builder
                .AddTransientSequenceReader<SelfCompletingSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync),
            endpoint => endpoint.OnError(policy => policy.Retry(1)));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            string sequence = string.Join("+", (await messages.ToListAsync()).Select(message => message.ContentEventOne));

            if (processing.TrySetResult())
            {
                await processed.Task.WaitAsync(Timeout);

                if (isFailing)
                    throw new InvalidOperationException("Retry!");
            }

            sequences.Add(sequence);
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "A1" });
        await processing.Task.WaitAsync(Timeout);

        foreach (string content in new[] { "B1", "A2", "B2", "B3" })
        {
            await ProduceAsync(new TestEventOne { ContentEventOne = content });
        }

        await AsyncTestingUtil.WaitAsync(() => sequences.Contains("B1+B2+B3"), Timeout / 2);
        sequences.ShouldContain("B1+B2+B3");
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        processed.SetResult();
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        // All the messages that follow the failed one are consumed again with it
        sequences.Count(sequence => sequence == "B1+B2+B3").ShouldBe(isFailing ? 2 : 1);
        sequences.SelectMany(sequence => sequence.Split('+')).Distinct().Order().ShouldBe(["A1", "A2", "B1", "B2", "B3"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    [Fact]
    public async Task CustomSequence_ShouldBeConsumedAgain_WhenItHoldsMessageWhileReconnecting()
    {
        TestingCollection<string> sequences = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            builder => builder
                .AddTransientSequenceReader<HoldingSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync),
            logEventsCollector: logEventsCollector);

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages) =>
            sequences.Add(string.Join("+", (await messages.ToListAsync()).Select(message => message.ContentEventOne)));

        await ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.CountChannelReadings() >= 3);
        logEventsCollector.CountChannelReadings().ShouldBeGreaterThanOrEqualTo(3);

        await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        await ProduceAsync(new TestEventOne { ContentEventOne = "3" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        sequences.ShouldBe(["1+2+3"]);
    }

    // The messages of the completed sequence count, even if the pending one holds back their offsets
    [Fact]
    public async Task Commit_ShouldNotWaitForNextMessage_WhenCommittingEachTwoMessagesAndPreviousSequenceIsCompleted()
    {
        await RunConsumerAsync(
            builder => builder
                .AddTransientSequenceReader<InterleavedSequenceReader>()
                .AddDelegateSubscriber(async Task (IAsyncEnumerable<TestEventOne> messages) => await messages.ToListAsync()),
            configureConsumer: consumer => consumer.CommitOffsetEach(2));

        foreach (string content in new[] { "A1", "B1", "B2", "B3", "A2", "A3" })
        {
            await ProduceAsync(new TestEventOne { ContentEventOne = content });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(6);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("reconnect")]
    [InlineData("seek")]
    public async Task Commit_ShouldWaitForOutcomeOfPreviousSequence_WhenProcessingIsCanceled(string cause)
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource processing = CreateSignal();
        TaskCompletionSource aborting = CreateSignal();
        TaskCompletionSource otherProcessed = CreateSignal();
        TaskCompletionSource<long> committedWhileAborting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunConsumerAsync(builder => builder
            .AddTransientSequenceReader<TestEventOneSequenceReader>()
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1,
                    (context, next, cancellationToken) =>
                    {
                        if (context.Envelope is IInboundEnvelope<TestEventOne>)
                            context.TransactionManager.Aborting.AddHandler(HoldAbortAsync);

                        return next(context, cancellationToken);
                    }))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleSequenceAsync)
            .AddDelegateSubscriber<TestEventTwo>(HandleOtherAsync));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in messages.WithCancellation(cancellationToken))
            {
                received.Add(message.ContentEventOne);
            }
        }

        async ValueTask HoldAbortAsync(ConsumerPipelineContext context)
        {
            aborting.TrySetResult();
            await otherProcessed.Task.WaitAsync(Timeout);

            // Nothing signals the wait of the commit, therefore the delay only makes it likely that a commit that doesn't wait is noticed
            await Task.Delay(100);
            committedWhileAborting.TrySetResult(DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName));
        }

        // Completes, ignoring the cancellation, while the previous sequence is still being aborted
        async Task HandleOtherAsync(TestEventTwo message)
        {
            received.Add(message.ContentEventTwo);

            if (!processing.TrySetResult())
                return;

            await aborting.Task.WaitAsync(Timeout);
            otherProcessed.SetResult();
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "one" });

        // Unlike the other messages, a chunked one doesn't break the sequence
        await ProduceChunkedAsync(new TestEventTwo { ContentEventTwo = "other" });
        await processing.Task.WaitAsync(Timeout);

        if (cause == "seek")
        {
            ((KafkaConsumer)Consumer).Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        }
        else if (cause == "reconnect")
        {
            await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        }
        else
        {
            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
            DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
            await Consumer.StartAsync();
        }

        (await committedWhileAborting.Task.WaitAsync(Timeout)).ShouldBe(0);
        await AsyncTestingUtil.WaitAsync(() => received.Count == 4);

        // Breaks the sequence
        await ProduceAsync(new TestEventTwo { ContentEventTwo = "last" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        received.ShouldBe(["one", "other", "one", "other", "last"]);
    }

    [Fact]
    public async Task CustomSequence_ShouldBeCompletedAfterRestart_WhenSkippedBecauseOfStop()
    {
        TestingCollection<string> sequences = [];
        TaskCompletionSource processing = CreateSignal();
        TaskCompletionSource aborted = CreateSignal();

        await RunConsumerAsync(
            builder => builder
                .AddTransientSequenceReader<TestEventOneSequenceReader>()
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1,
                        (context, next, cancellationToken) =>
                        {
                            if (context.Envelope is IInboundEnvelope<TestEventOne>)
                                context.TransactionManager.Aborted.AddHandler(SignalAborted);

                            return next(context, cancellationToken);
                        }))
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleSequenceAsync)
                .AddDelegateSubscriber<TestEventTwo>(HandleOtherAsync),
            endpoint => endpoint.OnError(policy => policy.Skip()));

        ValueTask SignalAborted(ConsumerPipelineContext context)
        {
            aborted.TrySetResult();

            return ValueTask.CompletedTask;
        }

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages, CancellationToken cancellationToken)
        {
            try
            {
                sequences.Add(string.Join("+", (await messages.ToListAsync(cancellationToken)).Select(message => message.ContentEventOne)));
            }
            catch (OperationCanceledException exception)
            {
                throw new InvalidOperationException("Not recognized as caused by the stop", exception);
            }
        }

        // Completes only after the sequence was skipped
        async Task HandleOtherAsync(TestEventTwo message)
        {
            if (processing.TrySetResult())
                await aborted.Task.WaitAsync(Timeout);
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "one" });
        await ProduceAsync(new TestEventOne { ContentEventOne = "two" });
        await ProduceChunkedAsync(new TestEventTwo());
        await processing.Task.WaitAsync(Timeout);

        await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        await Consumer.StartAsync();
        await ProduceAsync(new TestEventOne { ContentEventOne = "three" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        sequences.ShouldBe(["one+two+three"]);
    }

    [Theory]
    [InlineData(BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1)]
    [InlineData(BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData(BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    public async Task Commit_ShouldIncludeMessage_WhenDroppedByCustomBehavior(int sortIndex)
    {
        TestingCollection<string?> received = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => received.Add(message.ContentEventOne))
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        sortIndex,
                        (context, next, cancellationToken) => context.Envelope.GetKafkaOffset().Offset == 1
                            ? ValueTask.CompletedTask
                            : next(context, cancellationToken))),
            logEventsCollector: logEventsCollector);

        for (int i = 0; i < 2; i++)
        {
            await ProduceAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        received.ShouldBe(["0"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
        logEventsCollector.Count(IntegrationLogEvents.DroppedMessageSkipped.EventId).ShouldBe(1);
        logEventsCollector.Contains(IntegrationLogEvents.DroppedMessageSkipped.EventId, "[0]@1").ShouldBeTrue();
    }

    // The background task that ends the batch once its processing returned is blocked until the next message is read
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_ShouldBeProcessed_WhenPreviousOneIsDroppedByCustomBehavior(bool ignoreUnhandled)
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource nextMessageRead = CreateSignal();
        LogEventsCollector logEventsCollector = new((collector, message) =>
        {
            if (message.Contains("processing seems completed but the sequence is still pending", StringComparison.Ordinal))
                nextMessageRead.Task.Wait(TimeSpan.FromSeconds(1));

            if (collector.CountChannelReadings() >= 3)
                nextMessageRead.TrySetResult();
        });

        await RunConsumerAsync(
            builder => builder
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.Publisher - 1,
                        (context, next, cancellationToken) => context.Envelope.GetKafkaOffset().Offset == 0
                            ? ValueTask.CompletedTask
                            : next(context, cancellationToken))),
            endpoint =>
            {
                endpoint.EnableBatchProcessing(1);

                if (ignoreUnhandled)
                    endpoint.IgnoreUnhandledMessages();
            },
            logEventsCollector: logEventsCollector);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne message in batch)
            {
                received.Add(message.ContentEventOne);
            }
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "dropped" });
        await ProduceAsync(new TestEventOne { ContentEventOne = "processed" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.Contains(IntegrationLogEvents.DroppedMessageSkipped.EventId, "[0]@0"));

        received.ShouldBe(["processed"]);
        logEventsCollector.Count(IntegrationLogEvents.DroppedMessageSkipped.EventId).ShouldBe(1);
    }

    [Fact]
    public async Task Commit_ShouldIncludeBatch_WhenMessageIsIgnoredMeanwhileAndCommittingEachTwoMessages()
    {
        TestingCollection<int> batches = [];

        await RunConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync),
            endpoint => endpoint.EnableBatchProcessing(2).IgnoreUnhandledMessages(),
            configureConsumer: consumer => consumer.CommitOffsetEach(2));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch) => batches.Add((await batch.ToListAsync()).Count);

        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventTwo());
        await ProduceAsync(new TestEventOne());
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        batches.ShouldBe([2, 2]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    [Fact]
    public async Task Commit_ShouldIncludeAllBatches_WhenMessageIsIgnoredWhileBatchOfOtherPartitionCompletes()
    {
        TestingCollection<int> batches = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync),
            endpoint => endpoint.EnableBatchProcessing(2).IgnoreUnhandledMessages(),
            configureConsumer: consumer => consumer.CommitOffsetEach(2),
            partitionsCount: 2,
            logEventsCollector: logEventsCollector);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch) => batches.Add((await batch.ToListAsync()).Count);

        // Until both channels wait for a message, then until the first one is done with its two messages
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.CountChannelReadings() == 2);
        await ProduceAsync(new TestEventOne(), 1);
        await ProduceAsync(new TestEventTwo(), 1);
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.CountChannelReadings() == 4);

        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventOne());
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.GetStoredKafkaOffsets().Contains(2));

        await ProduceAsync(new TestEventOne(), 1);
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        batches.ShouldBe([2, 2]);
        GetCommittedOffset(0).ShouldBe(2);
        GetCommittedOffset(1).ShouldBe(3);
    }

    [Fact]
    public async Task Commit_ShouldCountDroppedBatchOnlyOnce_WhenCommittingEachThreeMessages()
    {
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            builder => builder.AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, (_, _, _) => ValueTask.CompletedTask)),
            endpoint => endpoint.EnableBatchProcessing(1),
            logEventsCollector: logEventsCollector,
            configureConsumer: consumer => consumer.CommitOffsetEach(3));

        for (int i = 1; i <= 2; i++)
        {
            await ProduceAsync(new TestEventOne());

            // Logged once the message is committed to the consumer
            await AsyncTestingUtil.WaitAsync(() => logEventsCollector.Count(IntegrationLogEvents.DroppedMessageSkipped.EventId) == i);
            logEventsCollector.Count(IntegrationLogEvents.DroppedMessageSkipped.EventId).ShouldBe(i);
        }

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        await ProduceAsync(new TestEventOne());
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    // Only the first message of a batch or custom sequence goes through the behaviors sorted after the sequencer
    [Theory]
    [InlineData("batch", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, true)]
    [InlineData("batch", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, false)]
    [InlineData("batch of chunked", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, true)]
    [InlineData("batch of chunked", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, false)]
    [InlineData("custom sequence", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, true)]
    [InlineData("custom sequence", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, false)]
    [InlineData("chunked", BrokerBehaviorsSortIndexes.Consumer.Deserializer - 1, false)]
    [InlineData("chunked", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, false)]
    public async Task Commit_ShouldIncludeSequence_WhenDroppedByCustomBehavior(string kind, int sortIndex, bool ignoreUnhandled)
    {
        TestingCollection<string?> received = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            builder =>
            {
                builder.AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        sortIndex,
                        (context, next, cancellationToken) => context.Envelope.GetKafkaOffset().Offset < 2
                            ? ValueTask.CompletedTask
                            : next(context, cancellationToken)));

                if (kind == "chunked")
                    builder.AddDelegateSubscriber<TestEventOne>(message => received.Add(message.ContentEventOne));
                else
                    builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync);

                if (kind == "custom sequence")
                    builder.AddTransientSequenceReader<TestEventOneSequenceReader>();
            },
            endpoint =>
            {
                if (ignoreUnhandled)
                    endpoint.IgnoreUnhandledMessages();

                if (kind.StartsWith("batch", StringComparison.Ordinal))
                    endpoint.EnableBatchProcessing(1);
            },
            logEventsCollector: logEventsCollector);

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await foreach (TestEventOne message in messages)
            {
                received.Add(message.ContentEventOne);
            }
        }

        if (kind.EndsWith("chunked", StringComparison.Ordinal))
            await ProduceChunkedAsync(new TestEventOne { ContentEventOne = "dropped" });
        else
            await ProduceAsync(new TestEventOne { ContentEventOne = "dropped" });

        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.Contains(IntegrationLogEvents.DroppedMessageSkipped.EventId, "[0]@0"));

        received.ShouldBeEmpty();
        logEventsCollector.Count(IntegrationLogEvents.DroppedMessageSkipped.EventId).ShouldBe(1);
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Theory]
    [InlineData("batch", "stop", true)]
    [InlineData("batch", "reconnect", true)]
    [InlineData("batch", "reconnect", false)]
    [InlineData("batch", "seek", true)]
    [InlineData("batch", "seek", false)]
    [InlineData("custom sequence", "stop", true)]
    [InlineData("custom sequence", "reconnect", true)]
    [InlineData("custom sequence", "seek", false)]
    [InlineData("chunked", "stop", false)]
    [InlineData("chunked", "reconnect", false)]
    [InlineData("chunked", "seek", false)]
    public async Task Commit_ShouldNotIncludeSequence_WhenCustomBehaviorReturnsBecauseOfCancellation(
        string kind,
        string cause,
        bool ignoreUnhandled)
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource waiting = CreateSignal();
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            builder =>
            {
                builder.AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(BrokerBehaviorsSortIndexes.Consumer.Publisher - 1, WaitAsync));

                if (kind == "chunked")
                    builder.AddDelegateSubscriber<TestEventOne>(message => received.Add(message.ContentEventOne));
                else
                    builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync);

                if (kind == "custom sequence")
                    builder.AddTransientSequenceReader<TestEventOneSequenceReader>();
            },
            endpoint =>
            {
                if (ignoreUnhandled)
                    endpoint.IgnoreUnhandledMessages();

                if (kind == "batch")
                    endpoint.EnableBatchProcessing(3);
            },
            logEventsCollector: logEventsCollector);

        // Like a rate limiter
        async ValueTask WaitAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            if (waiting.TrySetResult())
            {
                try
                {
                    await Task.Delay(Timeout, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            await next(context, cancellationToken);
        }

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await foreach (TestEventOne message in messages)
            {
                received.Add(message.ContentEventOne);
            }
        }

        if (kind == "chunked")
            await ProduceChunkedAsync(new TestEventOne { ContentEventOne = "0" });
        else
            await ProduceAsync(new TestEventOne { ContentEventOne = "0" });

        await waiting.Task.WaitAsync(Timeout);

        switch (cause)
        {
            case "stop":
                await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
                GetCommittedOffset(0).ShouldBe(0);
                await Consumer.StartAsync();
                break;
            case "reconnect":
                await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
                break;
            default:
                ((KafkaConsumer)Consumer).Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
                break;
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 3);
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        received.ShouldBe(["0", "1", "2"]);
        logEventsCollector.Count(IntegrationLogEvents.DroppedMessageSkipped.EventId).ShouldBe(0);
    }

    [Theory]
    [InlineData("stop", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1)]
    [InlineData("stop", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("stop", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("reconnect", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("seek of other partition", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    public async Task Commit_ShouldNotIncludeMessage_WhenCustomBehaviorReturnsBecauseOfCancellation(string cause, int sortIndex)
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource waiting = CreateSignal();
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => received.Add(message.ContentEventOne))
                .AddSingletonBrokerBehavior(new DelegateConsumerBehavior(sortIndex, WaitAsync)),
            configureConsumer: consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2,
            logEventsCollector: logEventsCollector);

        // Like a rate limiter
        async ValueTask WaitAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            if (context.Envelope.GetKafkaOffset().Offset == 1 && !waiting.Task.IsCompleted)
            {
                waiting.SetResult();

                try
                {
                    await Task.Delay(Timeout, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            await next(context, cancellationToken);
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "0" });
        await ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await waiting.Task.WaitAsync(Timeout);

        if (cause == "stop")
        {
            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await AsyncTestingUtil.WaitAsync(() => GetCommittedOffset(0) == 1);
            GetCommittedOffset(0).ShouldBe(1);
            await Consumer.StartAsync();
        }
        else if (cause == "reconnect")
        {
            await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        }
        else
        {
            ((KafkaConsumer)Consumer).Seek(new TopicPartitionOffset(DefaultTopicName, 1, 0));
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        received.ShouldBe(["0", "1", "2"]);
        logEventsCollector.Contains(IntegrationLogEvents.DroppedMessageSkipped.EventId, "[0]@1").ShouldBeFalse();
    }

    // The sequence doesn't track the messages that its subscriber never pulled
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commit_ShouldIncludeBatch_WhenItIsNeverEnumerated(bool isSkipped)
    {
        int batchesCount = 0;

        await RunConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatch),
            endpoint => endpoint.EnableBatchProcessing(3).OnError(policy => policy.Skip()));

        void HandleBatch(IAsyncEnumerable<TestEventOne> batch)
        {
            Interlocked.Increment(ref batchesCount);

            if (isSkipped)
                throw new InvalidOperationException("Skip!");
        }

        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventOne());
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        batchesCount.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commit_ShouldIncludeFilteredOrUnhandledMessage_WhenItFollowsBatch(bool isFiltered)
    {
        TestingCollection<int> batches = [];

        await RunConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync),
            endpoint =>
            {
                endpoint.EnableBatchProcessing(2).IgnoreUnhandledMessages();

                if (isFiltered)
                    endpoint.Filter(message => message is TestEventOne);
            });

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch) => batches.Add((await batch.ToListAsync()).Count);

        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventTwo());
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        batches.ShouldBe([2]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    // A subscriber of the single messages doesn't handle the batches
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commit_ShouldNotIncludeUnhandledMessage_WhenBatchHasNoSubscriber(bool hasSingleMessageSubscriber)
    {
        await RunConsumerAsync(
            builder =>
            {
                if (hasSingleMessageSubscriber)
                    builder.AddDelegateSubscriber<TestEventOne>(_ => { });
            },
            endpoint => endpoint.EnableBatchProcessing(3));

        await ProduceAsync(new TestEventOne());
        await ProduceAsync(new TestEventOne());
        await AsyncTestingUtil.WaitAsync(() => Consumer.StatusInfo.Status == ConsumerStatus.Stopped, Timeout);

        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
    }

    [Fact]
    public async Task Commit_ShouldIncludeIgnoredMessages_WhenBatchHasNoSubscriber()
    {
        await RunConsumerAsync(_ => { }, endpoint => endpoint.EnableBatchProcessing(2).IgnoreUnhandledMessages());

        for (int i = 0; i < 3; i++)
        {
            await ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    // The first message of the batch, which identifies the failed attempts, isn't processed by the subscriber
    [Fact]
    public async Task Batch_ShouldBeSkippedOnceRetriesAreExhausted_WhenPrecededByUnhandledMessage()
    {
        int attempts = 0;

        await RunConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync),
            endpoint => endpoint.EnableBatchProcessing(3).IgnoreUnhandledMessages().OnError(policy => policy.Retry(2).ThenSkip()));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await batch.ToListAsync();
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("Retry!");
        }

        await ProduceAsync(new TestEventTwo());

        for (int i = 0; i < 3; i++)
        {
            await ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        attempts.ShouldBe(3);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(4);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Batch_ShouldNotBeProcessedAgain_WhenSkippedWhileNextMessageIsRolledBack(int retries)
    {
        TestingCollection<string> batches = [];
        TaskCompletionSource processing = CreateSignal();
        LogEventsCollector logEventsCollector = new();
        int attempts = 0;

        await RunConsumerAsync(
            builder => builder
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 1,
                        (context, next, cancellationToken) =>
                            context.Envelope.GetKafkaOffset().Offset == 1 && Interlocked.Increment(ref attempts) <= retries
                                ? throw new TimeoutException("Retry!")
                                : next(context, cancellationToken))),
            endpoint => endpoint
                .EnableBatchProcessing(10, TimeSpan.FromMilliseconds(100))
                .OnError(policy => policy.Retry(retries, retry => retry.ApplyTo<TimeoutException>()).ThenSkip()),
            logEventsCollector: logEventsCollector);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            List<TestEventOne> messages = await batch.ToListAsync();
            batches.Add(string.Join("+", messages.Select(message => message.ContentEventOne)));

            if (messages[0].ContentEventOne != "poison")
                return;

            // Fails only once the rollback of the next message is ending the channel
            processing.TrySetResult();
            await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping, Timeout);
            throw new InvalidOperationException("Skip!");
        }

        await ProduceAsync(new TestEventOne { ContentEventOne = "poison" });
        await processing.Task.WaitAsync(Timeout);
        await ProduceAsync(new TestEventOne { ContentEventOne = "next" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(Timeout);

        batches.ShouldBe(["poison", "next"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
        logEventsCollector.ContainsChannelStopping().ShouldBeTrue();
    }

    [Fact]
    public async Task Commit_ShouldIncludeSkippedMessage_WhenBatchOfOtherPartitionIsPending()
    {
        TaskCompletionSource processing = CreateSignal();
        TaskCompletionSource lastMessageReceived = CreateSignal();
        int skipsCount = 0;
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback>();
        callback.OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref skipsCount);

                return Task.CompletedTask;
            });

        await RunConsumerAsync(
            builder => builder
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync)
                .AddSingletonErrorPolicyCallback(callback),
            endpoint => endpoint.EnableBatchProcessing(10).OnError(policy => policy.Skip(skip => skip.ApplyTo<JsonException>())),
            consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne message in batch)
            {
                processing.TrySetResult();

                if (message.ContentEventOne == "last")
                    lastMessageReceived.TrySetResult();
            }
        }

        await ProduceAsync(new TestEventOne());
        await processing.Task.WaitAsync(Timeout);
        await GetProducer(1).RawProduceAsync(
            "{ invalid"u8.ToArray(),
            [new MessageHeader(DefaultMessageHeaders.MessageType, typeof(TestEventOne).AssemblyQualifiedName)]);
        await AsyncTestingUtil.WaitAsync(() => GetCommittedOffset(1) == 1);

        GetCommittedOffset(0).ShouldBe(0);
        GetCommittedOffset(1).ShouldBe(1);

        // The skipped message isn't consumed again
        await Consumer.Client.ReconnectAsync();
        await ProduceAsync(new TestEventOne { ContentEventOne = "last" }, 1);
        await lastMessageReceived.Task.WaitAsync(Timeout);

        skipsCount.ShouldBe(1);
    }

    private static TaskCompletionSource CreateSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task RunConsumerAsync(
        Action<SilverbackBuilder> configure,
        Action<KafkaConsumerEndpointConfigurationBuilder<object>>? configureEndpoint = null,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        int partitionsCount = 1,
        LogEventsCollector? logEventsCollector = null) =>
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging(logging =>
                {
                    if (logEventsCollector != null)
                        logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace);
                })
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
                            .Consume<object>(endpoint =>
                            {
                                endpoint.ConsumeFrom(DefaultTopicName);
                                configureEndpoint?.Invoke(endpoint);
                            });

                        configureConsumer?.Invoke(consumer);
                    }));

            configure.Invoke(builder);
        });

    private long GetCommittedOffset(int partition) =>
        DefaultConsumerGroup.GetCommittedOffset(new TopicPartition(DefaultTopicName, partition))?.Offset.Value ?? 0;

    private IProducer GetProducer(int partition = 0, string topic = DefaultTopicName)
    {
        TopicPartition topicPartition = new(topic, partition);

        if (!_producers.TryGetValue(topicPartition, out IProducer? producer))
        {
            producer = Helper.GetProducer(configuration => configuration
                .WithBootstrapServers("PLAINTEXT://e2e")
                .Produce<object>(endpoint => endpoint.ProduceTo(topic, partition)));

            _producers[topicPartition] = producer;
        }

        return producer;
    }

    private async Task ProduceAsync(object message, int partition = 0, string topic = DefaultTopicName) =>
        await GetProducer(partition, topic).ProduceAsync(message);

    private async Task ProduceChunkedAsync<TMessage>(TMessage message, int partition = 0, string topic = DefaultTopicName)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        string key = Guid.NewGuid().ToString("N");
        IProducer producer = GetProducer(partition, topic);

        await producer.RawProduceAsync(payload[..10], HeadersHelper.GetChunkHeaders(key, 0, 2, typeof(TMessage)));
        await producer.RawProduceAsync(payload[10..], HeadersHelper.GetChunkHeaders(key, 1, 2, typeof(TMessage)));
    }

    // Matches each message with the pending sequence of the same letter
    private sealed class InterleavedSequenceReader : ISequenceReader
    {
        public bool HandlesRawMessages => false;

        public ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) =>
            ValueTask.FromResult(context.Envelope is IInboundEnvelope<TestEventOne>);

        public async ValueTask<ISequence> GetSequenceAsync(ConsumerPipelineContext context)
        {
            string sequenceId = ((IInboundEnvelope<TestEventOne>)context.Envelope).Message!.ContentEventOne![..1];

            return await context.SequenceStore.GetAsync<TripletSequence>(sequenceId) is { IsPending: true } sequence
                ? sequence
                : await context.SequenceStore.AddAsync(new TripletSequence(sequenceId, context));
        }
    }

    // Matches each message with the pending sequence of the same letter. The one of the A is completed by its timeout.
    private sealed class SelfCompletingSequenceReader : ISequenceReader
    {
        public bool HandlesRawMessages => false;

        public ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) =>
            ValueTask.FromResult(context.Envelope is IInboundEnvelope<TestEventOne>);

        public async ValueTask<ISequence> GetSequenceAsync(ConsumerPipelineContext context)
        {
            string sequenceId = ((IInboundEnvelope<TestEventOne>)context.Envelope).Message!.ContentEventOne![..1];

            return await context.SequenceStore.GetAsync<SelfCompletingSequence>(sequenceId) is { IsPending: true } sequence
                ? sequence
                : await context.SequenceStore.AddAsync(new SelfCompletingSequence(sequenceId, context));
        }
    }

    private sealed class SelfCompletingSequence : Sequence
    {
        public SelfCompletingSequence(string sequenceId, ConsumerPipelineContext context)
            : base(sequenceId, context, timeout: sequenceId == "A" ? TimeSpan.FromMilliseconds(200) : null)
        {
            TotalLength = 3;
        }

        protected override Task OnTimeoutElapsedAsync() => CompleteAsync();
    }

    private sealed class UnprocessedOffsetsCallback : IKafkaOffsetCommittedCallback
    {
        private readonly ConcurrentDictionary<TopicPartitionOffset, bool> _processed;

        public UnprocessedOffsetsCallback(ConcurrentDictionary<TopicPartitionOffset, bool> processed)
        {
            _processed = processed;
        }

        public TestingCollection<string> Violations { get; } = [];

        public Task OnOffsetsCommittedAsync(KafkaOffsetCommittedCallbackContext context)
        {
            foreach (TopicPartitionOffsetError committed in context.CommittedOffsets.Offsets)
            {
                for (long offset = 0; offset < committed.Offset.Value; offset++)
                {
                    if (!_processed.ContainsKey(new TopicPartitionOffset(committed.TopicPartition, offset)))
                        Violations.Add($"{committed.TopicPartition}@{committed.Offset} committed before {offset} was processed");
                }
            }

            return Task.CompletedTask;
        }
    }
}
