// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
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
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public partial class RawSequencerConsumerBehaviorTests
{
    private const string Key = "message";

    [Fact]
    public async Task HandleAsync_ShouldStageFirstChunk()
    {
        using ChunkingHarness harness = new();
        ConsumerPipelineContext context = harness.CreateContext(0, 3, [1, 2]);

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        BufferedChunk chunk = context.BufferedChunk.ShouldNotBeNull();
        chunk.Index.ShouldBe(0);
        chunk.Payload.ShouldBe([1, 2]);
        BufferedChunkedMessage message = chunk.Message.ShouldNotBeNull();
        message.Context.ShouldBeSameAs(context);
        message.Key.ShouldBe(new ChunkedMessageKey("test", Key));

        // Added only once the pipeline of the chunk completed
        message.LastIndex.ShouldBe(-1);
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_ShouldStageNextChunk()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 3);
        ConsumerPipelineContext context = harness.CreateContext(1, 3, [2]);

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        context.ChunkedMessage.ShouldBeNull();
        context.BufferedChunk.ShouldNotBeNull();
        context.BufferedChunk.Message.ShouldBeSameAs(message);
        context.BufferedChunk.Index.ShouldBe(1);
        context.BufferedChunk.Payload.ShouldBe([2]);
        message.LastIndex.ShouldBe(0);
        harness.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
    }

    [Fact]
    public async Task HandleAsync_ShouldStageChunk_WhenPayloadIsNull()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 3);
        ConsumerPipelineContext context = harness.CreateContext(1, 3, []);
        context.Envelope.RawMessage = null;

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        context.BufferedChunk.ShouldBe(new BufferedChunk(message, 1));
    }

    [Fact]
    public async Task HandleAsync_ShouldStageRepeatedChunkWithoutReadingPayload()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(1, 3);
        ConsumerPipelineContext context = harness.CreateContext(1, 3, new FailingStream());

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        context.BufferedChunk.ShouldBe(new BufferedChunk(message, 1));
        harness.Logger.DidNotReceive(LogLevel.Warning, null);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(null, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the harness is disposed")]
    public async Task HandleAsync_ShouldProcessMessageInContextOfFirstChunk_WhenLastChunkIsReceived(int? chunksCount, bool isLast)
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(1, chunksCount);
        ConsumerPipelineContext context = harness.CreateContext(2, chunksCount, [9], isLast: isLast);
        byte[]? payload = null;
        bool isOpenWhileProcessing = true;
        harness.OnProcessing = async processedContext =>
        {
            payload = await processedContext.Envelope.RawMessage.ReadAllAsync();
            isOpenWhileProcessing = !harness.Incarnation.ChunkedMessages.IsEmpty;
        };

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBe([message.Context]);
        payload.ShouldBe([0, 1, 9]);
        isOpenWhileProcessing.ShouldBeFalse();
        context.BufferedChunk.ShouldBeNull();
        context.MessageContext.ShouldBeSameAs(message.Context);
        harness.Consumer.GroupedChunks.Single().Count.ShouldBe(3);
    }

    [Fact]
    public async Task HandleAsync_ShouldProcessMessageInChildActivityOfFirstChunk()
    {
        using ChunkingHarness harness = new();
        using Activity firstChunkActivity = new Activity("first-chunk").AddBaggage("tenant", "acme").Start();
        BufferedChunkedMessage message = harness.OpenMessage(0, 2);
        firstChunkActivity.Stop();
        using Activity lastChunkActivity = new Activity("last-chunk").Start();
        Activity? processingActivity = null;
        harness.OnProcessing = _ =>
        {
            processingActivity = Activity.Current;
            return Task.CompletedTask;
        };

        await harness.HandleAsync(harness.CreateContext(1, 2, [2]));

        harness.ProcessedContexts.ShouldBe([message.Context]);
        processingActivity.ShouldNotBeNull();
        processingActivity.ParentSpanId.ShouldBe(firstChunkActivity.SpanId);
        processingActivity.GetBaggageItem("tenant").ShouldBe("acme");
        processingActivity.GetTagItem(ActivityTagNames.SequenceId).ShouldBe($"chunk-{Key}");
        lastChunkActivity.GetTagItem(ActivityTagNames.SequenceId).ShouldBe($"chunk-{Key}");
        processingActivity.IsStopped.ShouldBeTrue();
        harness.ActivityEnricher.Received(1).EnrichInboundActivity(processingActivity, message.Context.Envelope);
        Activity.Current.ShouldBeSameAs(lastChunkActivity);
    }

    [Fact]
    public async Task HandleAsync_ShouldRethrowAndSetChunkedMessage_WhenProcessingFails()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 2);
        ConsumerPipelineContext context = harness.CreateContext(1, 2, [2]);
        harness.OnProcessing = _ => throw new InvalidOperationException("Failed.");

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(() => harness.HandleAsync(context));

        // The transaction handler applies the error policies to the message instead of the last chunk, which isn't processed alone if a
        // previous behavior calls next again
        exception.Message.ShouldBe("Failed.");
        context.CurrentStepIndex.ShouldBe(context.Pipeline.Count);
        message.Context.CurrentStepIndex.ShouldBe(0);
        context.MessageContext.ShouldBeSameAs(message.Context);
    }

    [Theory]
    [InlineData("orphan")]
    [InlineData("without key")]
    [InlineData("first without key")]
    [InlineData("earlier")]
    [InlineData("negative")]
    [InlineData("negative orphan")]
    [InlineData("negative with single chunk")]
    public async Task HandleAsync_ShouldLogAndDiscardStrayChunkAlone(string scenario)
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(2, 5);
        ConsumerPipelineContext context = scenario switch
        {
            "orphan" => harness.CreateContext(1, 5, [1], "other"),
            "without key" => harness.CreateContext(1, 5, [1], null),
            "first without key" => harness.CreateContext(0, 5, [1], null),
            "earlier" => harness.CreateContext(1, 5, [1]),
            "negative" => harness.CreateContext(-1, 5, [1]),
            "negative orphan" => harness.CreateContext(-1, 5, [1], "other"),
            _ => harness.CreateContext(-1, 1, [1])
        };

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        context.BufferedChunk.ShouldBeNull();
        context.ChunkedMessage.ShouldBeNull();
        harness.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
        message.LastIndex.ShouldBe(2);
        harness.Logger.Received(LogLevel.Warning, null, null, 1084, expectedCount: 1);
        harness.Logger.DidNotReceive(LogLevel.Warning, null, null, 1083);
    }

    [Fact]
    public async Task HandleAsync_ShouldSkipMessageAndDiscardChunk_WhenChunkIsMissing()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(1, 5);
        ConsumerPipelineContext context = harness.CreateContext(3, 5, [1]);

        await harness.HandleAsync(context);

        await message.Context.TransactionManager.Received(1).RollbackAsync(null, true);
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
        harness.ProcessedContexts.ShouldBeEmpty();
        context.BufferedChunk.ShouldBeNull();
        harness.Logger.Received(LogLevel.Warning, null, null, 1083, expectedCount: 1);
        harness.Logger.DidNotReceive(LogLevel.Warning, null, null, 1084);
    }

    [Fact]
    public async Task HandleAsync_ShouldSkipMessageAndStartAgain_WhenFirstChunkIsRepeated()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 3);
        ConsumerPipelineContext context = harness.CreateContext(0, 3, [7]);

        await harness.HandleAsync(context);

        await message.Context.TransactionManager.Received(1).RollbackAsync(null, true);
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
        context.BufferedChunk.ShouldNotBeNull();
        context.BufferedChunk.Message.ShouldNotBeNull();
        context.BufferedChunk.Message.Context.ShouldBeSameAs(context);
        context.BufferedChunk.Payload.ShouldBe([7]);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(0, 1, true)]
    [InlineData(1, 1, false)]
    public async Task HandleAsync_ShouldProcessMessage_WhenNotMadeOfSeveralChunks(int? index, int? count, bool isOpenMessageSkipped)
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 3);
        ConsumerPipelineContext context = harness.CreateContext(index, count, [1]);
        ConsumerPipelineContext otherContext = harness.CreateContext(index, count, [1], null);
        using Activity activity = new Activity("message").Start();

        await harness.HandleAsync(otherContext);
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeFalse();
        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBe([otherContext, context]);
        context.ChunkedMessage.ShouldBeNull();
        activity.GetTagItem(ActivityTagNames.SequenceId).ShouldBeNull();
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBe(isOpenMessageSkipped);
        await message.Context.TransactionManager.Received(isOpenMessageSkipped ? 1 : 0).RollbackAsync(null, true);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(0, 1)]
    [InlineData(-1, 3)]
    public async Task HandleAsync_ShouldLeaveChunkToNextReader_WhenReadingIsStopping(int index, int count)
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 3);
        ConsumerPipelineContext context = harness.CreateContext(index, count, [1]);
        harness.IsReadingStopping = true;

        await harness.HandleAsync(context);

        context.BufferedChunk.ShouldBe(new BufferedChunk());
        harness.ProcessedContexts.ShouldBeEmpty();
        message.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        harness.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
        harness.Logger.DidNotReceive(LogLevel.Warning, null);
    }

    [Fact]
    public async Task HandleAsync_ShouldLeaveChunkToNextReader_WhenStoppingTokenIsCanceled()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 2);
        harness.StoppingToken = new CancellationToken(true);
        ConsumerPipelineContext context = harness.CreateContext(1, 2, [1]);

        await harness.HandleAsync(context);

        context.BufferedChunk.ShouldBe(new BufferedChunk());
        harness.ProcessedContexts.ShouldBeEmpty();
        harness.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
    }

    [Fact]
    public async Task HandleAsync_ShouldPassCancellationTokenOfLastChunk_WhenMessageIsComplete()
    {
        using ChunkingHarness harness = new();
        using CancellationTokenSource cancellationTokenSource = new();
        harness.OpenMessage(0, 2);

        await harness.HandleAsync(harness.CreateContext(1, 2, [1]), cancellationTokenSource.Token);

        harness.ProcessedCancellationTokens.ShouldBe([cancellationTokenSource.Token]);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotLeaveChunkToNextReader_WhenOnlyPipelineTokenIsCanceled()
    {
        using ChunkingHarness harness = new();
        ConsumerPipelineContext context = harness.CreateContext(0, 3, [1]);

        // The token was replaced by another behavior, e.g. to apply a timeout: the reading isn't ending
        await harness.HandleAsync(context, new CancellationToken(true));

        context.BufferedChunk.ShouldNotBeNull();
        context.BufferedChunk.Message.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(0, 1)]
    [InlineData(2, 3)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the harness is disposed")]
    public async Task HandleAsync_ShouldLeaveChunkToNextReader_WhenReadingIsStoppingAfterSkippingMessage(int index, int count)
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 3);
        ConsumerPipelineContext context = harness.CreateContext(index, count, [1]);

        // E.g. because the message couldn't be skipped, which stops the consumer
        message.Context.TransactionManager.RollbackAsync(null, true).Returns(_ =>
        {
            harness.IsReadingStopping = true;
            return Task.FromException<bool>(new InvalidOperationException("Not skippable."));
        });

        await harness.HandleAsync(context);

        context.BufferedChunk.ShouldBe(new BufferedChunk());
        harness.ProcessedContexts.ShouldBeEmpty();
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task HandleAsync_ShouldThrowAndKeepMessage_WhenPayloadCannotBeRead(int index)
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(0, 2);
        ConsumerPipelineContext context = harness.CreateContext(index, 2, new FailingStream());

        await Should.ThrowAsync<IOException>(() => harness.HandleAsync(context));

        // Only the failed chunk is handled by the error policies
        context.BufferedChunk.ShouldBeNull();
        context.ChunkedMessage.ShouldBeNull();
        message.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        message.LastIndex.ShouldBe(0);
        harness.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task HandleAsync_ShouldThrowAndKeepMessage_WhenMemoryCannotBeReserved(int count)
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(1, count);
        ConsumerPipelineContext context = harness.CreateContext(2, count, [2]);

        // The length of this stream can't exceed the one of its buffer
        using MemoryStream fullStream = new(new byte[2]);
        FieldInfo contentField = typeof(BufferedChunkedMessage)
            .GetField("_content", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull();
        contentField.SetValue(message, fullStream);

        await Should.ThrowAsync<NotSupportedException>(() => harness.HandleAsync(context));

        // Only the failed chunk is handled by the error policies
        context.BufferedChunk.ShouldBeNull();
        context.ChunkedMessage.ShouldBeNull();
        message.LastIndex.ShouldBe(1);
        harness.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
        harness.Consumer.GroupedChunks.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldReserveIdentifier_WhenChunkIsRepeated()
    {
        using ChunkingHarness harness = new();
        BufferedChunkedMessage message = harness.OpenMessage(1, 3);
        List<IBrokerMessageIdentifier> identifiers = message.BrokerMessageIdentifiers.ShouldBeOfType<List<IBrokerMessageIdentifier>>();

        while (identifiers.Count < identifiers.Capacity)
        {
            message.Add(new BufferedChunk(message, 1), new TestOffset("test", "10"));
        }

        await harness.HandleAsync(harness.CreateContext(1, 3, [1]));

        identifiers.Capacity.ShouldBeGreaterThan(identifiers.Count);
    }

    [Fact]
    public async Task HandleAsync_ShouldThrow_WhenPayloadOfFirstChunkCannotBeRead()
    {
        using ChunkingHarness harness = new();
        ConsumerPipelineContext context = harness.CreateContext(0, 2, new FailingStream());

        await Should.ThrowAsync<IOException>(() => harness.HandleAsync(context));

        context.BufferedChunk.ShouldBeNull();
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
    }

    [Theory]
    [InlineData("message")]
    [InlineData("single chunk")]
    [InlineData("first chunk of other message")]
    [InlineData("orphan chunk")]
    [InlineData("orphan chunk without key")]
    [InlineData("orphan chunk while message has no key")]
    public async Task HandleAsync_ShouldSkipOpenMessageFirst_WhenOtherMessageOfSameSourceIsReceivedAndCommitIsCumulative(string scenario)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer());
        BufferedChunkedMessage message = harness.OpenMessage(0, 3, scenario == "orphan chunk while message has no key" ? null : Key);
        ConsumerPipelineContext context = scenario switch
        {
            "message" => harness.CreateContext(null, null, [1], "other"),
            "single chunk" => harness.CreateContext(0, 1, [1], "other"),
            "first chunk of other message" => harness.CreateContext(0, 2, [1], "other"),
            "orphan chunk" => harness.CreateContext(1, 2, [1], "other"),
            "orphan chunk while message has no key" => harness.CreateContext(1, 3, [1]),
            _ => harness.CreateContext(1, 3, [1], null)
        };
        int skippedBeforeProcessing = 0;
        harness.OnProcessing = _ =>
        {
            skippedBeforeProcessing = message.Context.TransactionManager.ReceivedCalls().Count();
            return Task.CompletedTask;
        };

        await harness.HandleAsync(context);

        await message.Context.TransactionManager.Received(1).RollbackAsync(null, true);
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
        harness.Logger.Received(LogLevel.Warning, null, null, 1083, expectedCount: 1);
        harness.ProcessedContexts.Count.ShouldBe(scenario is "message" or "single chunk" ? 1 : 0);
        skippedBeforeProcessing.ShouldBe(harness.ProcessedContexts.Count);
        (context.BufferedChunk != null).ShouldBe(scenario == "first chunk of other message");
    }

    [Theory]
    [InlineData(1, Key, false)]
    [InlineData(-1, Key, false)]
    [InlineData(-1, Key, true)]
    [InlineData(-1, "other", false)]
    [InlineData(-1, "other", true)]
    [InlineData(-1, null, true)]
    public async Task HandleAsync_ShouldDiscardOnlyStrayChunk_WhenCommitIsCumulative(int index, string? key, bool isLast)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer());
        BufferedChunkedMessage message = harness.OpenMessage(2, 5);
        ConsumerPipelineContext context = harness.CreateContext(index, 5, new FailingStream(), key, isLast);

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        context.BufferedChunk.ShouldBeNull();
        harness.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
        harness.Logger.Received(LogLevel.Warning, null, null, 1084, expectedCount: 1);
        harness.Logger.DidNotReceive(LogLevel.Warning, null, null, 1083);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task HandleAsync_ShouldDiscardChunkWithNegativeIndex_WhenNoMessageIsBeingReceived(bool isBuffered, bool isLast)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer(isBuffered));
        ConsumerPipelineContext context = harness.CreateContext(-1, null, [1], isLast: isLast);

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        context.BufferedChunk.ShouldBeNull();
        harness.SequenceStore.ShouldBeEmpty();
        harness.Logger.Received(LogLevel.Warning, null, null, 1084, expectedCount: 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked while the message is handled, which is awaited")]
    public async Task HandleAsync_ShouldLeaveMessageToNextReader_WhenReadingIsStoppingWhileOpenMessageIsBroken(bool isStoppingWhenSkipping)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer());
        BufferedChunkedMessage message = harness.OpenMessage(0, 3);
        ConsumerPipelineContext context = harness.CreateContext(null, null, [1], "other");
        harness.IsReadingStopping = !isStoppingWhenSkipping;
        message.Context.TransactionManager.RollbackAsync(null, true).Returns(_ =>
        {
            harness.IsReadingStopping = true;
            return Task.FromResult(true);
        });

        await harness.HandleAsync(context);

        harness.ProcessedContexts.ShouldBeEmpty();
        context.BufferedChunk.ShouldBe(new BufferedChunk());
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBe(isStoppingWhenSkipping);
    }

    [Theory]
    [InlineData("batch", true)]
    [InlineData("stream", true)]
    [InlineData("custom sequence", true)]
    [InlineData("partitions processed together", true)]
    [InlineData("custom raw sequence", false)]
    [InlineData("independent partitions", false)]
    public async Task HandleAsync_ShouldBufferChunksOnlyWhereMessageMustBeComplete(string scenario, bool isBuffered)
    {
        ISequenceReader customReader = Substitute.For<ISequenceReader>();
        customReader.HandlesRawMessages.Returns(scenario == "custom raw sequence");
        CumulativeChunkAssemblingConsumer consumer = CreateCumulativeConsumer(scenario == "partitions processed together");
        using ChunkingHarness harness = new(consumer, scenario.StartsWith("custom", StringComparison.Ordinal) ? [customReader] : []);
        TestConsumerEndpointConfiguration configuration = new("test")
        {
            Batch = scenario == "batch" ? new BatchSettings { Size = 2 } : null,
            AllowStreaming = scenario == "stream"
        };
        ConsumerPipelineContext context = harness.CreateContext(0, 3, new MemoryStream([1]), endpointConfiguration: configuration);
        harness.OnProcessing = static processedContext => processedContext.Envelope.RawMessage.ReadAllAsync().AsTask();

        await harness.HandleAsync(context);

        (context.BufferedChunk != null).ShouldBe(isBuffered);
        harness.SequenceStore.OfType<ChunkSequence>().Count().ShouldBe(isBuffered ? 0 : 1);
    }

    [Theory]
    [InlineData("message", 1)]
    [InlineData("single chunk", 1)]
    [InlineData("first chunk", 0)]
    [InlineData("first chunk of other message", 0)]
    [InlineData("orphan chunk", 0)]
    [InlineData("gap", 0)]
    public async Task HandleAsync_ShouldAbortPendingSequenceAsIncomplete_WhenChunksAreNotConsecutive(string scenario, int expectedProcessedCount)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer(false));
        ChunkSequence sequence = await StartSequenceAsync(harness, 2);
        ConsumerPipelineContext context = scenario switch
        {
            "message" => harness.CreateContext(null, null, [1], "other"),
            "single chunk" => harness.CreateContext(0, 1, [1], "other"),
            "first chunk" => harness.CreateContext(0, 5, [1]),
            "first chunk of other message" => harness.CreateContext(0, 5, [1], "other"),
            "orphan chunk" => harness.CreateContext(1, 5, [1], "other"),
            _ => harness.CreateContext(3, 5, [1])
        };

        await harness.HandleAsync(context);

        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.IncompleteSequence);
        sequence.Length.ShouldBe(2);
        harness.ProcessedContexts.Count(processedContext => processedContext == context && processedContext.Sequence == null)
            .ShouldBe(expectedProcessedCount);
        harness.SequenceStore.OfType<ChunkSequence>().Any(pendingSequence => pendingSequence == sequence).ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, Key, false)]
    [InlineData(-1, Key, false)]
    [InlineData(-1, Key, true)]
    [InlineData(-1, "other", false)]
    [InlineData(-1, "other", true)]
    public async Task HandleAsync_ShouldDiscardOnlyStrayChunk_WhenSequenceIsPending(int index, string key, bool isLast)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer(false));
        ChunkSequence sequence = await StartSequenceAsync(harness, 3);
        ConsumerPipelineContext context = harness.CreateContext(index, 5, [1], key, isLast);

        await harness.HandleAsync(context);

        sequence.IsPending.ShouldBeTrue();
        sequence.Length.ShouldBe(3);
        context.Sequence.ShouldBeNull();
        harness.ProcessedContexts.ShouldNotContain(context);
        harness.Logger.Received(LogLevel.Warning, null, null, 1084, expectedCount: 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task HandleAsync_ShouldLogAndDiscardStrayChunk_WhenSequenceIsComplete(int index)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer(false));
        ChunkSequence sequence = await StartSequenceAsync(harness, 4);

        // Done by the behaviors that aren't in the pipeline, once the message is processed
        ((ISequenceImplementation)sequence).CompleteSequencerBehaviorsTask();
        ((ISequenceImplementation)sequence).NotifyProcessingCompleted();

        await harness.HandleAsync(harness.CreateContext(4, 5, [4]));
        sequence.IsComplete.ShouldBeTrue();
        ConsumerPipelineContext context = harness.CreateContext(index, 5, [1]);

        await harness.HandleAsync(context);

        sequence.Length.ShouldBe(5);
        context.Sequence.ShouldBeNull();
        harness.ProcessedContexts.ShouldNotContain(context);
        harness.Logger.Received(LogLevel.Warning, null, null, 1084, expectedCount: 1);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldDiscardMessage_WhenCustomRawSequenceIsComplete()
    {
        ISequence sequence = CreateSequence();
        sequence.IsComplete.Returns(true);
        sequence.Length.Returns(1);
        sequence.TotalLength.Returns(1);
        ISequenceReader customReader = Substitute.For<ISequenceReader>();
        customReader.HandlesRawMessages.Returns(true);
        customReader.CanHandleAsync(Arg.Any<ConsumerPipelineContext>()).Returns(true);
        customReader.GetSequenceAsync(Arg.Any<ConsumerPipelineContext>()).Returns(sequence);
        using ChunkingHarness harness = new(CreateCumulativeConsumer(false), customReader);
        ConsumerPipelineContext context = harness.CreateContext(null, null, [1]);

        await harness.HandleAsync(context);

        context.Sequence.ShouldBeNull();
        harness.ProcessedContexts.ShouldBeEmpty();
        harness.Logger.DidNotReceive(LogLevel.Warning, null);
    }

    [Fact]
    public async Task HandleAsync_ShouldIgnoreRepeatedChunk_WhenSequenceIsPending()
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer(false));
        ChunkSequence sequence = await StartSequenceAsync(harness, 2);

        await harness.HandleAsync(harness.CreateContext(1, 5, [1]));

        sequence.IsPending.ShouldBeTrue();
        sequence.LastIndex.ShouldBe(1);
        harness.Logger.DidNotReceive(LogLevel.Warning, null, null, 1084);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(1, 3)]
    public async Task HandleAsync_ShouldNotAbortPendingSequence_WhenConsumerDoesNotAssembleChunks(int? index, int? count)
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer(false));
        ChunkSequence sequence = await StartSequenceAsync(harness, 1);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            harness.CreateContext(index, count, [1], "other").Envelope,
            sequenceStore: harness.SequenceStore,
            pipeline: [Substitute.For<IConsumerBehavior>()]);

        await harness.HandleAsync(context);

        sequence.IsPending.ShouldBeTrue();
    }

    [Fact]
    public async Task BreakIncompleteMessageAsync_ShouldSkipOpenMessageAndCommitFailedOneWithIt()
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer());
        BufferedChunkedMessage message = harness.OpenMessage(1, 3);
        ConsumerPipelineContext context = harness.CreateContext(2, 3, [1]);

        await RawSequencerConsumerBehavior.BreakIncompleteMessageAsync(context).WaitAsync(Timeout, CancellationToken.None);

        await message.Context.TransactionManager.Received(1).RollbackAsync(null, true);
        message.BrokerMessageIdentifiers.Last().ShouldBe(context.Envelope.BrokerMessageIdentifier);
        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
        harness.Logger.Received(LogLevel.Warning, null, null, 1083, expectedCount: 1);
    }

    [Fact]
    public async Task BreakIncompleteMessageAsync_ShouldAbortPendingSequence()
    {
        using ChunkingHarness harness = new(CreateCumulativeConsumer(false));
        ChunkSequence sequence = await StartSequenceAsync(harness, 2);

        await RawSequencerConsumerBehavior.BreakIncompleteMessageAsync(harness.CreateContext(2, 5, [1]))
            .WaitAsync(Timeout, CancellationToken.None);

        sequence.AbortReason.ShouldBe(SequenceAbortReason.IncompleteSequence);
    }

    [Theory]
    [InlineData("nothing to break")]
    [InlineData("not cumulative commit")]
    [InlineData("message in sequence")]
    [InlineData("reading stopping")]
    public async Task BreakIncompleteMessageAsync_ShouldDoNothing_WhenNoMessageIsBroken(string scenario)
    {
        using ChunkingHarness harness = new(scenario == "not cumulative commit" ? null : CreateCumulativeConsumer());
        BufferedChunkedMessage? message = scenario == "nothing to break" ? null : harness.OpenMessage(1, 3);
        ConsumerPipelineContext context = harness.CreateContext(2, 3, [1]);
        harness.IsReadingStopping = scenario == "reading stopping";

        if (scenario == "message in sequence")
            context.SetSequence(CreateSequence(), false);

        await RawSequencerConsumerBehavior.BreakIncompleteMessageAsync(context).WaitAsync(Timeout, CancellationToken.None);

        harness.Incarnation.ChunkedMessages.IsEmpty.ShouldBe(message == null);
        message?.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        harness.Logger.DidNotReceive(LogLevel.Warning, null);
    }

    // The chunks are read by a subscriber while they are received
    private static async Task<ChunkSequence> StartSequenceAsync(ChunkingHarness harness, int receivedChunksCount)
    {
        harness.OnProcessing = static context => context.Envelope.RawMessage.ReadAllAsync().AsTask();

        for (int i = 0; i < receivedChunksCount; i++)
        {
            await harness.HandleAsync(harness.CreateContext(i, 5, [(byte)i]));
        }

        return harness.SequenceStore.OfType<ChunkSequence>().Single();
    }

    private static CumulativeChunkAssemblingConsumer CreateCumulativeConsumer(bool alwaysBuffersChunks = true)
    {
        CumulativeChunkAssemblingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>();
        consumer.AlwaysBuffersChunks = alwaysBuffersChunks;
        return consumer;
    }

    private sealed class FailingStream : MemoryStream
    {
        public override bool CanRead => true;

        public override byte[] ToArray() => throw new IOException("Failed.");

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Failed.");

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            throw new IOException("Failed.");
    }

    private sealed class ChunkingHarness : IDisposable
    {
        private readonly RawSequencerConsumerBehavior _behavior;

        private readonly IServiceProvider _serviceProvider;

        private readonly List<ConsumerPipelineContext> _processedContexts = [];

        private readonly List<CancellationToken> _processedCancellationTokens = [];

        private int _nextOffset;

        public ChunkingHarness(ChunkAssemblingConsumer? consumer = null, params ISequenceReader[] customReaders)
        {
            Consumer = consumer ?? RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();

            IActivityEnricherFactory enricherFactory = Substitute.For<IActivityEnricherFactory>();
            enricherFactory.GetEnricher(Arg.Any<EndpointConfiguration>(), Arg.Any<IServiceProvider>()).Returns(ActivityEnricher);
            _serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
                services
                    .AddFakeLogger()
                    .AddSilverback()
                    .WithConnectionToMessageBroker()
                    .Services.AddSingleton(enricherFactory));
            Incarnation = new ChannelIncarnation(Consumer);
            SequenceStore = new SequenceStore(Substitute.For<ISilverbackLogger>(), () => IsReadingStopping)
            {
                Incarnation = Incarnation
            };
            _behavior = new RawSequencerConsumerBehavior(
                [new ChunkSequenceReader(), new BatchSequenceReader(), .. customReaders],
                new SilverbackLogger<RawSequencerConsumerBehavior>(new MappedLevelsLogger<RawSequencerConsumerBehavior>([], Logger)));
        }

        public IBrokerActivityEnricher ActivityEnricher { get; } = Substitute.For<IBrokerActivityEnricher>();

        public ChunkAssemblingConsumer Consumer { get; }

        public SequenceStore SequenceStore { get; }

        public LoggerSubstitute<RawSequencerConsumerBehavior> Logger { get; } = new(LogLevel.Trace);

        public ChannelIncarnation Incarnation { get; }

        public bool IsReadingStopping { get; set; }

        public CancellationToken StoppingToken { get; set; }

        public Func<ConsumerPipelineContext, Task>? OnProcessing { get; set; }

        public IReadOnlyList<ConsumerPipelineContext> ProcessedContexts => _processedContexts;

        public IReadOnlyList<CancellationToken> ProcessedCancellationTokens => _processedCancellationTokens;

        public ConsumerPipelineContext CreateContext(int? index, int? count, byte[] payload, string? key = Key, bool isLast = false) =>
            CreateContext(index, count, new MemoryStream(payload), key, isLast);

        public ConsumerPipelineContext CreateContext(
            int? index,
            int? count,
            Stream payload,
            string? key = Key,
            bool isLast = false,
            TestConsumerEndpointConfiguration? endpointConfiguration = null)
        {
            MessageHeaderCollection headers = [];

            if (index != null)
                headers.Add(DefaultMessageHeaders.ChunkIndex, index);

            if (count != null)
                headers.Add(DefaultMessageHeaders.ChunksCount, count);

            if (isLast)
                headers.Add(DefaultMessageHeaders.IsLastChunk, true);

            if (key != null)
            {
                headers.Add(ChunkAssemblingConsumer.KeyHeaderName, key);
                headers.Add(DefaultMessageHeaders.MessageKey, key);
            }

            TestConsumerEndpoint endpoint = endpointConfiguration == null
                ? TestConsumerEndpoint.GetDefault()
                : new TestConsumerEndpoint("test", endpointConfiguration);
            InboundEnvelope envelope = new(
                payload,
                headers,
                endpoint,
                Consumer,
                new TestOffset("test", $"{_nextOffset++}"));

            return ConsumerPipelineContextHelper.CreateSubstitute(
                envelope,
                _serviceProvider,
                consumer: Consumer,
                sequenceStore: SequenceStore,
                pipeline: [_behavior, Substitute.For<IConsumerBehavior>()],
                stoppingToken: StoppingToken);
        }

        // The payload of each chunk is its index
        public BufferedChunkedMessage OpenMessage(int lastIndex, int? count, string? key = Key)
        {
            ConsumerPipelineContext context = CreateContext(0, count, [0], key);
            BufferedChunkedMessage message = new(
                new ChunkedMessageKey("test", key),
                count,
                context,
                new SilverbackLogger<RawSequencerConsumerBehavior>(new MappedLevelsLogger<RawSequencerConsumerBehavior>([], Logger)));

            for (int i = 0; i <= lastIndex; i++)
            {
                message.Add(new BufferedChunk(message, i, [(byte)i]), new TestOffset("test", $"{_nextOffset++}"));
            }

            Incarnation.ChunkedMessages.Add(message);
            return message;
        }

        public Task HandleAsync(ConsumerPipelineContext context, CancellationToken cancellationToken = default) =>
            _behavior.HandleAsync(
                    context,
                    async (processedContext, processedCancellationToken) =>
                    {
                        _processedContexts.Add(processedContext);
                        _processedCancellationTokens.Add(processedCancellationToken);

                        if (OnProcessing != null)
                            await OnProcessing(processedContext);
                    },
                    cancellationToken)
                .AsTask()
                .WaitAsync(Timeout, CancellationToken.None);

        public void Dispose() => SequenceStore.Dispose();
    }
}
