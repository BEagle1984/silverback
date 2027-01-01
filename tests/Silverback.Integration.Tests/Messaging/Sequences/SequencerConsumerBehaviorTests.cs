// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public class SequencerConsumerBehaviorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task HandleAsync_ShouldReplaceSequence_WhenItKeepsRefusingMessageWithoutBeingAborted()
    {
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: sequenceStore);

        // A custom sequence disposed while still pending refuses every message without being aborted
        ISequence refusingSequence = CreateSequence("refusing", AddToSequenceResult.Failed);
        ISequence newSequence = CreateSequence("new", AddToSequenceResult.Success(1));
        bool isRefusingSequenceRemoved = false;
        sequenceStore.RemoveAsync(refusingSequence).Returns(_ =>
        {
            isRefusingSequenceRemoved = true;
            return ValueTask.CompletedTask;
        });

        // The reader returns the sequence found in the store, like the real readers do
        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context).Returns(_ => ValueTask.FromResult(isRefusingSequenceRemoved ? newSequence : refusingSequence));

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        // Run on another thread, since the endless loop would block the test thread
        await Task.Run(() => behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask()).WaitAsync(Timeout);

        // Removed only after refusing the message twice (a single failure is a legitimate retry case, e.g. completed by its timeout)
        await refusingSequence.Received(2).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        await sequenceStore.Received(1).RemoveAsync(refusingSequence);
        await newSequence.Received(1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
    }

    [Theory]
    [InlineData(true, false, SequenceAbortReason.ConsumerAborted)]
    [InlineData(false, true, SequenceAbortReason.ConsumerAborted)]
    [InlineData(false, false, SequenceAbortReason.Error)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldAbortSequence_WhenProcessingIsCanceled(
        bool isConsumerStopping,
        bool isIncarnationEnding,
        SequenceAbortReason expectedReason)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        using CancellationTokenSource cancellationTokenSource = new();
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SequenceAbortReason> abortReasonTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ISequence sequence = CreateSequence("new", AddToSequenceResult.Success(1));
        sequence.IsNew.Returns(true);
        sequence.AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>()).Returns(call =>
        {
            abortReasonTaskCompletionSource.TrySetResult(call.Arg<SequenceAbortReason>());
            return Task.CompletedTask;
        });

        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context).Returns(sequence);

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.ProcessingTask = processingTaskCompletionSource.Task;
                return ValueTask.CompletedTask;
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        // The subscriber throws when the operation is canceled, either by the consumer stop, the revocation or for another reason
        if (isConsumerStopping)
            await cancellationTokenSource.CancelAsync();

        if (isIncarnationEnding)
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        processingTaskCompletionSource.SetException(new OperationCanceledException());

        SequenceAbortReason abortReason = await abortReasonTaskCompletionSource.Task.WaitAsync(Timeout);
        abortReason.ShouldBe(expectedReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldAddRefusedMessageToNewSequenceUnlessStopping_WhenRefusingSequenceIsCommittedOnAbort(bool isStopping)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        using CancellationTokenSource cancellationTokenSource = new();

        if (isStopping)
            await cancellationTokenSource.CancelAsync();

        // The sequence refused the message because of its timeout and is then committed on abort (e.g. skipped)
        TaskCompletionSource abortTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISequence refusingSequence = CreateSequence("refusing", new AddToSequenceResult(false, AbortTask: abortTaskCompletionSource.Task));
        ISequence newSequence = CreateSequence("new", AddToSequenceResult.Success(1));
        int getSequenceCount = 0;

        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context)
            .Returns(_ => ValueTask.FromResult(Interlocked.Increment(ref getSequenceCount) == 1 ? refusingSequence : newSequence));

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        Task handleTask = behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, cancellationTokenSource.Token).AsTask();

        // Nothing else is asynchronous: when stopping, the pipeline returns only once the sequence is aborted
        handleTask.IsCompleted.ShouldBe(!isStopping);
        abortTaskCompletionSource.SetResult();
        await handleTask.WaitAsync(Timeout);

        // When stopping, the message is left out (and consumed again after the restart), like when refused by an aborted sequence
        await newSequence.Received(isStopping ? 0 : 1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        context.Sequence.ShouldBe(isStopping ? refusingSequence : newSequence);
    }

    [Fact]
    public async Task HandleAsync_ShouldAwaitAbort_WhenMessageIsRefusedByAbortedSequence()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        TaskCompletionSource abortTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISequence sequence = CreateSequence("aborted", AddToSequenceResult.Aborted(abortTaskCompletionSource.Task));
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(
            sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = context.Incarnation });
        sequence.Context.Returns(sequenceContext);
        context.Incarnation.Ledger.Add(new BrokerMessage(context.Envelope.BrokerMessageIdentifier));

        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        Task handleTask = behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask();

        // Nothing else is asynchronous: the transaction handler gets back the control only once the sequence is aborted
        handleTask.IsCompleted.ShouldBeFalse();
        abortTaskCompletionSource.SetResult();
        await handleTask.WaitAsync(Timeout);

        await sequence.Received(1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());

        // The message shares the outcome of the sequence
        sequenceContext.DeliveryTransaction.Deliveries.ShouldHaveSingleItem()
            .Message.Identifier.ShouldBe(context.Envelope.BrokerMessageIdentifier);
    }

    [Theory]
    [InlineData(true, false, new[] { "1" })]
    [InlineData(true, true, new[] { "1", "2" })]
    [InlineData(false, false, new string[0])]
    public async Task HandleAsync_ShouldReportMessageSkippedWithItsChunks_WhenIgnoredBySequence(
        bool isIgnored,
        bool isChunked,
        string[] expectedResolvedOffsets)
    {
        List<BrokerMessage> resolvedMessages = [];
        ChunkAssemblingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();
        ChannelIncarnation incarnation = new(
            consumer,
            CancellationToken.None,
            onResolved: resolved =>
            {
                resolvedMessages.AddRange(resolved);
                return true;
            });
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = incarnation },
            identifier: new TestOffset("test", "1"));
        BrokerMessage[] messages = [new(new TestOffset("test", "1")), new(new TestOffset("test", "2"))];
        messages.ForEach(message => incarnation.Ledger.Add(message));

        if (isChunked)
        {
            BufferedChunkedMessage chunkedMessage = new(
                new ChunkedMessageKey("test", "key"),
                2,
                context,
                Substitute.For<ISilverbackLogger>());
            chunkedMessage.Add(new BufferedChunk(chunkedMessage, 0, [1]), messages[0].Identifier);
            chunkedMessage.Add(new BufferedChunk(chunkedMessage, 1, [2]), messages[1].Identifier);
            chunkedMessage.Assemble();
        }

        ISequence sequence = CreateSequence("sequence", isIgnored ? AddToSequenceResult.Ignored : AddToSequenceResult.Success(1));
        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        resolvedMessages.Select(message => ((TestOffset)message.Identifier).Value).ShouldBe(expectedResolvedOffsets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_ShouldCommitIgnoredMessageWithItsChunks_WhenCommitIsCumulative(bool isChunked)
    {
        CumulativeChunkAssemblingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>();
        TestOffset[] offsets = isChunked ? [new TestOffset("test", "1"), new TestOffset("test", "2")] : [new TestOffset("test", "1")];
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, identifier: offsets[0]);

        if (isChunked)
        {
            BufferedChunkedMessage chunkedMessage = new(new ChunkedMessageKey("test", "key"), 2, context, Substitute.For<ISilverbackLogger>());
            chunkedMessage.Add(new BufferedChunk(chunkedMessage, 0, [1]), offsets[0]);
            chunkedMessage.Add(new BufferedChunk(chunkedMessage, 1, [2]), offsets[1]);
            chunkedMessage.Assemble();
        }

        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, CreateSequence("sequence", AddToSequenceResult.Ignored))],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        await consumer.Received(1).CommitSkippedAsync(Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers =>
            identifiers.SequenceEqual(offsets)));
        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    // A behavior that waits (e.g. a rate limiter) can return without publishing the sequence just because it was canceled. Its token can
    // also be canceled by another behavior (e.g. to apply a timeout), and the messages aren't consumed again then.
    [Theory]
    [InlineData("canceled", true)]
    [InlineData("canceled after being published", false)]
    [InlineData("canceled without being consumed again", false)]
    [InlineData("canceled without cumulative commit", true)]
    [InlineData("consumed again without being canceled", false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task HandleAsync_ShouldThrowCancellation_WhenBehaviorReturnsBecauseOfIt(string scenario, bool isThrowing)
    {
        IConsumerBehavior publisher = Substitute.For<IConsumerBehavior>();
        publisher.SortIndex.Returns(BrokerBehaviorsSortIndexes.Consumer.Publisher);
        IConsumer consumer = scenario == "canceled without cumulative commit"
            ? RequestHandlingConsumer.CreateSubstitute()
            : RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>();
        using ConsumerPipelineContext otherContext = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            pipeline: [Substitute.For<IConsumerBehavior>(), publisher]);
        using CancellationTokenSource cancellationTokenSource = new();
        using ConsumerPipelineContext context = otherContext.Clone();
        context.TransactionManager = new ConsumerTransactionManager(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        ISequence sequence = CreateSequence("sequence", AddToSequenceResult.Success(0));
        sequence.IsNew.Returns(true);
        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        Task handleTask = behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                if (scenario == "canceled after being published")
                    pipelineContext.CurrentStepIndex = 1;

                if (scenario != "canceled without being consumed again")
                    pipelineContext.Incarnation.NotifyRepositioned();

                if (scenario != "consumed again without being canceled")
                    await cancellationTokenSource.CancelAsync();
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        if (isThrowing)
            await Should.ThrowAsync<OperationCanceledException>(() => handleTask);
        else
            await handleTask;

        await sequence.Received(scenario == "canceled after being published" ? 1 : 0).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task HandleAsync_ShouldAddMessageToSequenceTransaction_WhenSequenceHoldsItWithoutPushingIt()
    {
        CumulativeCommitConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer);
        IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;
        context.Incarnation.Ledger.Add(new BrokerMessage(identifier));
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = context.Incarnation });
        using HoldingSequence sequence = new("custom", sequenceContext);
        sequenceContext.SetSequence(sequence, true);
        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        sequenceContext.DeliveryTransaction.Deliveries.Select(delivery => delivery.Message.Identifier).ShouldBe([identifier]);
        sequenceContext.DeliveryTransaction.IsWaitingForInput.ShouldBeTrue();
        await consumer.DidNotReceive().CommitSkippedAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    // Otherwise the next message could be added to the sequence, which nobody receives
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_ShouldEndSequenceWithoutAddingMessage_WhenDroppedByBehavior(bool isDropped)
    {
        IConsumerBehavior publisher = Substitute.For<IConsumerBehavior>();
        publisher.SortIndex.Returns(BrokerBehaviorsSortIndexes.Consumer.Publisher);
        using ConsumerPipelineContext otherContext = ConsumerPipelineContextHelper.CreateSubstitute(
            pipeline: [Substitute.For<IConsumerBehavior>(), publisher]);
        using ConsumerPipelineContext context = otherContext.Clone();
        context.TransactionManager = new ConsumerTransactionManager(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        ISequence sequence = CreateSequence("sequence", AddToSequenceResult.Success(1));
        sequence.Context.Returns(context);
        sequence.IsNew.Returns(true);
        TaskCompletionSource abort = new();
        sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).Returns(abort.Task);
        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        Task handleTask = behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                if (!isDropped)
                    pipelineContext.CurrentStepIndex = 1;

                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask();

        // The next message is read only once the sequence ended
        handleTask.IsCompleted.ShouldBe(!isDropped);
        abort.SetResult();
        await handleTask.WaitAsync(Timeout);

        await sequence.Received(isDropped ? 1 : 0).AbortAsync(SequenceAbortReason.EnumerationAborted);
        await sequence.Received(isDropped ? 0 : 1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
    }

    // The sequences deriving from SequenceBase join their messages on their own, but nothing prevents implementing the interface directly.
    // The one that was aborted decides the outcome of the message that it refused as well, and might have been committed already.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HandleAsync_ShouldLetSequenceDecideOutcomeOfMessage(bool isSequenceAborted, bool isTransactionCompleted)
    {
        CumulativeCommitConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer);
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = context.Incarnation });
        IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;
        context.Incarnation.Ledger.Add(new BrokerMessage(identifier));
        ISequence sequence = CreateSequence(
            "custom",
            isSequenceAborted ? AddToSequenceResult.Aborted(Task.CompletedTask) : AddToSequenceResult.Success(1));
        sequence.Context.Returns(sequenceContext);

        if (isTransactionCompleted)
            sequenceContext.DeliveryTransaction.Outcome = DeliveryOutcome.Committed;

        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        sequenceContext.DeliveryTransaction.Deliveries.Select(delivery => delivery.Message.Identifier)
            .ShouldBe(isTransactionCompleted ? [] : [identifier]);

        // Nothing else would commit the message
        await consumer.Received(isTransactionCompleted ? 1 : 0).CommitSkippedAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single() == identifier));
    }

    // With MQTT, the sequence is recognized again only if it's replayed from the message that starts it
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task HandleAsync_ShouldLetSequenceDecideOutcome_WhenIgnoredMessageStartsSequence(
        bool isStartingSequence,
        bool isCommitCumulative,
        bool isDecidedBySequence)
    {
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer);
        context.Incarnation.Ledger.Add(new BrokerMessage(context.Envelope.BrokerMessageIdentifier));
        using ConsumerPipelineContext sequenceContext = CreateContextWithSameIncarnation(context);
        ISequence sequence = CreateSequence("sequence", AddToSequenceResult.Ignored);
        sequence.IsNew.Returns(isStartingSequence);
        sequence.Context.Returns(sequenceContext);

        await HandleNewSequenceAsync(context, sequence, new TaskCompletionSource().Task);

        sequenceContext.DeliveryTransaction.Deliveries.Count.ShouldBe(isDecidedBySequence ? 1 : 0);
        context.Incarnation.Ledger.TryDrop(context.Envelope.BrokerMessageIdentifier).ShouldBeFalse();
    }

    // A custom ISequence doesn't let the added messages join its transaction by itself
    [Fact]
    public async Task HandleAsync_ShouldLetSequenceDecideOutcome_WhenMessageIsPushedToCustomSequence()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        context.Incarnation.Ledger.Add(new BrokerMessage(context.Envelope.BrokerMessageIdentifier));
        using ConsumerPipelineContext sequenceContext = CreateContextWithSameIncarnation(context);
        ISequence sequence = CreateSequence("sequence", AddToSequenceResult.Success(1));
        sequence.Context.Returns(sequenceContext);

        await HandleNewSequenceAsync(context, sequence, Task.CompletedTask);

        sequenceContext.DeliveryTransaction.Deliveries.ShouldHaveSingleItem()
            .Message.Identifier.ShouldBe(context.Envelope.BrokerMessageIdentifier);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)] // The last message was added, but the subscriber is still processing it
    [InlineData(false, false, false)]
    public async Task HandleAsync_ShouldWaitForInput_WhenSequenceAcceptsMoreMessages(bool isPending, bool isCompleting, bool isWaiting)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(
            sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = context.Incarnation });
        IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;
        context.Incarnation.Ledger.Add(new BrokerMessage(identifier));
        ISequence sequence = CreateSequence("custom", AddToSequenceResult.Success(1));
        sequence.Context.Returns(sequenceContext);
        sequence.IsPending.Returns(isPending);
        sequence.IsCompleting.Returns(isCompleting);
        sequenceContext.ExpectInput(); // For the previous messages
        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        context.Incarnation.Ledger.AreWaitingForInput([identifier]).ShouldBe(isWaiting);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldDisposeNewSequenceAndAddMessageToAnotherOne_WhenItRefusesItsFirstMessage()
    {
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: sequenceStore);

        // The timeout elapsed before the first message was added
        ISequence refusingSequence = CreateSequence("refusing", AddToSequenceResult.Failed);
        refusingSequence.IsNew.Returns(true);
        ISequence newSequence = CreateSequence("new", AddToSequenceResult.Success(1));
        newSequence.IsNew.Returns(true);

        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context).Returns(ValueTask.FromResult(refusingSequence), ValueTask.FromResult(newSequence));

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        await sequenceStore.Received(1).RemoveAsync(refusingSequence);
        refusingSequence.Received(1).Dispose();
        await newSequence.Received(1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        await sequenceStore.DidNotReceive().RemoveAsync(newSequence);
        newSequence.DidNotReceive().Dispose();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldNotPublishNewSequence_WhenConsumerIsStopping()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        using CancellationTokenSource cancellationTokenSource = new();

        // Stopped while the new sequence was waiting for the previous ones (e.g. by the error policies of the previous batch)
        await cancellationTokenSource.CancelAsync();
        ISequence newSequence = CreateSequence("new", AddToSequenceResult.Success(1));
        newSequence.IsNew.Returns(true);

        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context).Returns(newSequence);

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());
        bool isPublished = false;

        // The stop cancellation rolls back the message, without applying the error policies
        await Should.ThrowAsync<OperationCanceledException>(() => behavior.HandleAsync(
                context,
                (_, _) =>
                {
                    isPublished = true;
                    return ValueTask.CompletedTask;
                },
                cancellationTokenSource.Token)
            .AsTask()
            .WaitAsync(Timeout));

        isPublished.ShouldBeFalse();
        await newSequence.DidNotReceive().AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        await newSequence.Received(1).AbortAsync(SequenceAbortReason.ConsumerAborted, Arg.Any<OperationCanceledException>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldNotPublishNewSequence_WhenReadingIsCanceled()
    {
        // The reading is canceled to roll back (or revoke) the partition, without stopping the consumer
        await using SequenceStore sequenceStore = new(new SilverbackLoggerSubstitute<SequenceStore>(), () => true);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: sequenceStore);
        ISequence newSequence = CreateSequence("new", AddToSequenceResult.Success(1));
        newSequence.IsNew.Returns(true);

        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context).Returns(newSequence);

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());
        bool isPublished = false;

        // The message is rolled back and consumed again after the seek, instead of being processed by a sequence aborted afterwards
        await Should.ThrowAsync<OperationCanceledException>(() => behavior.HandleAsync(
                context,
                (_, _) =>
                {
                    isPublished = true;
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None)
            .AsTask()
            .WaitAsync(Timeout));

        isPublished.ShouldBeFalse();
        await newSequence.DidNotReceive().AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        await newSequence.Received(1).AbortAsync(SequenceAbortReason.ConsumerAborted, Arg.Any<OperationCanceledException>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task HandleAsync_ShouldAddMessageToNewSequence_WhenBatchIsCompletedAfterBeingFound()
    {
        TestConsumerEndpointConfiguration endpointConfiguration = new("test")
        {
            Batch = new BatchSettings
            {
                Size = 10
            }
        };
        InboundEnvelope envelope = new(
            "message",
            Stream.Null,
            null,
            new TestConsumerEndpoint("test", endpointConfiguration),
            Substitute.For<IConsumer>(),
            new TestOffset());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(envelope);

        // The reader found the batch pending, but it was completed (e.g. by its max wait time) right afterwards
        using CompletableBatchSequence completedBatch = new("batch-1", context);
        await completedBatch.CompleteFromTestAsync();
        ISequence newSequence = CreateSequence("new", AddToSequenceResult.Success(1));
        int getSequenceCount = 0;

        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context)
            .Returns(_ => ValueTask.FromResult(Interlocked.Increment(ref getSequenceCount) == 1 ? completedBatch : newSequence));

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        // The message isn't skipped (and committed without being processed) but added to the next batch
        await newSequence.Received(1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        context.Sequence.ShouldBe(newSequence);
    }

    [Fact]
    public void SortIndex_ShouldReturnSequencerSortIndex()
    {
        SequencerConsumerBehavior behavior = new([], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        behavior.SortIndex.ShouldBe(BrokerBehaviorsSortIndexes.Consumer.Sequencer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldAbortPendingSequencesUnlessChunkedBeforeCallingNext_WhenNoReaderCanHandleMessage(bool isChunked)
    {
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        ISequence pendingSequence1 = CreateSequence("pending-1", AddToSequenceResult.Success(1));
        ISequence pendingSequence2 = CreateSequence("pending-2", AddToSequenceResult.Success(1));
        sequenceStore.GetPendingSequences().Returns([pendingSequence1, pendingSequence2], []);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: sequenceStore);

        if (isChunked)
        {
            context.ChunkedMessage = new BufferedChunkedMessage(
                new ChunkedMessageKey("topic", "key"),
                2,
                context,
                Substitute.For<ISilverbackLogger>());
        }

        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(false);

        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());
        ConsumerPipelineContext? nextContext = null;

        await behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                nextContext = pipelineContext;

                // A message that doesn't belong to a sequence interrupts the pending ones, which can't be completed anymore, unless it's chunked
                await pendingSequence1.Received(isChunked ? 0 : 1).AbortIfIncompleteAsync();
                await pendingSequence2.Received(isChunked ? 0 : 1).AbortIfIncompleteAsync();
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        nextContext.ShouldBeSameAs(context);
        await sequenceReader.DidNotReceive().GetSequenceAsync(Arg.Any<ConsumerPipelineContext>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldIgnoreRawSequenceReaders()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();

        ISequenceReader rawSequenceReader = Substitute.For<ISequenceReader>();
        rawSequenceReader.HandlesRawMessages.Returns(true);
        rawSequenceReader.CanHandleAsync(Arg.Any<ConsumerPipelineContext>()).Returns(true);

        SequencerConsumerBehavior behavior = new([rawSequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());
        bool isNextCalled = false;

        await behavior.HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        isNextCalled.ShouldBeTrue();
        await rawSequenceReader.DidNotReceive().CanHandleAsync(Arg.Any<ConsumerPipelineContext>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_ShouldCompleteSequencerBehaviorsTaskOfRawSequence(bool isNextFailing)
    {
        // The chunk sequence set by the RawSequencerConsumerBehavior, which awaits the processing by this behavior
        SubstitutableSequence rawSequence = Substitute.For<SubstitutableSequence>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequence: rawSequence);

        SequencerConsumerBehavior behavior = new([], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        Task handleTask = behavior.HandleAsync(
            context,
            (_, _) => isNextFailing ? ValueTask.FromException(new InvalidOperationException("test")) : ValueTask.CompletedTask,
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        if (isNextFailing)
            await Should.ThrowAsync<InvalidOperationException>(handleTask);
        else
            await handleTask;

        rawSequence.Received(1).CompleteSequencerBehaviorsTask();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldSkipMessage_WhenSequenceIsAlreadyComplete()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();

        // The message belongs to a sequence that is complete already (e.g. a duplicated chunk)
        ISequence completeSequence = CreateSequence("complete", AddToSequenceResult.Success(1));
        completeSequence.IsComplete.Returns(true);

        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, completeSequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());
        bool isNextCalled = false;

        await behavior.HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        isNextCalled.ShouldBeFalse();
        await completeSequence.DidNotReceive().AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        context.Sequence.ShouldBeNull();
        context.IsSequenceEnd.ShouldBeFalse();
    }

    // Completed by its timeout before or after a reader looking it up by itself returned it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldLookSequenceUpAgain_WhenCompletedByTimeout(bool isFound)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        using IncompleteSequence incompleteSequence = new("incomplete", context);
        SubstitutableSequence completeSequence = CreateSequenceCompletedByTimeout();
        ISequence newSequence = CreateSequence("new", AddToSequenceResult.Success(1));
        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context).Returns(
            ValueTask.FromResult<ISequence>(isFound ? completeSequence : incompleteSequence),
            ValueTask.FromResult(newSequence));
        SequencerConsumerBehavior behavior = new([sequenceReader], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        await newSequence.Received(1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        context.Sequence.ShouldBe(newSequence);
    }

    // Completed by its timeout after the reader returned it, and the message doesn't start another sequence. A custom reader might return
    // the complete sequence again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task HandleAsync_ShouldReportMessageAsSkipped_WhenRefusedAndNotPartOfAnotherSequence(bool isReturnedAgain)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        using IncompleteSequence incompleteSequence = new("incomplete", context);
        context.Incarnation.Ledger.Add(new BrokerMessage(context.Envelope.BrokerMessageIdentifier));
        SubstitutableSequence completeSequence = CreateSequenceCompletedByTimeout();
        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        int lookupsCount = 0;
        sequenceReader.GetSequenceAsync(context).Returns(_ => ++lookupsCount switch
        {
            1 => ValueTask.FromResult<ISequence>(completeSequence),
            <= 3 => ValueTask.FromResult<ISequence>(isReturnedAgain ? completeSequence : incompleteSequence),
            _ => throw new InvalidOperationException("The sequence must not be looked up again.")
        });
        SilverbackLoggerSubstitute<SequencerConsumerBehavior> logger = new();
        SequencerConsumerBehavior behavior = new([sequenceReader], logger);

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        await completeSequence.Received(1).AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>());
        string sequenceId = isReturnedAgain ? "complete" : "incomplete";
        logger.Received(
            LogLevel.Warning,
            null,
            $"Skipped incomplete sequence {sequenceId} (missing first message)",
            1017,
            expectedCount: 1);

        // Not in the ledger anymore, since its outcome is known
        context.Incarnation.Ledger.TryDrop(context.Envelope.BrokerMessageIdentifier).ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_ShouldSkipMessageAndLog_WhenSequenceIsIncomplete()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();

        // The first message of the sequence is missing (e.g. a chunk other than the first one consumed after a rebalance)
        using IncompleteSequence incompleteSequence = new("incomplete", context);

        SilverbackLoggerSubstitute<SequencerConsumerBehavior> logger = new();
        SequencerConsumerBehavior behavior = new([CreateSequenceReader(context, incompleteSequence)], logger);
        bool isNextCalled = false;

        await behavior.HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        isNextCalled.ShouldBeFalse();
        context.Sequence.ShouldBeNull();
        logger.Received(LogLevel.Warning, null, "Skipped incomplete sequence incomplete (missing first message)", 1017);
    }

    [Fact]
    public async Task HandleAsync_ShouldTagCurrentActivityWithSequenceId()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ISequence sequence = CreateSequence("sequence-1", AddToSequenceResult.Success(1));

        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        using Activity activity = new Activity("test").Start();

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        activity.GetTagItem(ActivityTagNames.SequenceId).ShouldBe("sequence-1");
    }

    [Fact]
    public async Task HandleAsync_ShouldMarkSequenceEnd_WhenSequenceIsCompleted()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();

        // The message completes the sequence: still pending when found by the reader, complete after being added
        ISequence sequence = CreateSequence("sequence", AddToSequenceResult.Success(1));
        sequence.IsComplete.Returns(false, true);

        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask().WaitAsync(Timeout);

        context.IsSequenceEnd.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldAbortSequenceAsEnumerationAborted_WhenProcessingCompletesBeforeSequenceIsComplete()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SequenceAbortReason> abortReasonTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ISequence sequence = CreateSequence("new", AddToSequenceResult.Success(1));
        sequence.IsNew.Returns(true);
        sequence.AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>()).Returns(call =>
        {
            abortReasonTaskCompletionSource.TrySetResult(call.Arg<SequenceAbortReason>());
            return Task.CompletedTask;
        });

        await HandleNewSequenceAsync(context, sequence, processingTaskCompletionSource.Task);

        // The subscriber returns without enumerating the whole sequence
        processingTaskCompletionSource.SetResult();

        // The abort releases the locks and commits the sequence
        SequenceAbortReason abortReason = await abortReasonTaskCompletionSource.Task.WaitAsync(Timeout);
        abortReason.ShouldBe(SequenceAbortReason.EnumerationAborted);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldNotAbortSequence_WhenProcessingCompletesWithCompletedSequence()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource completionCheckedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ISequence sequence = CreateSequence("new", AddToSequenceResult.Success(1));
        sequence.IsNew.Returns(true);
        sequence.IsCompleting.Returns(_ =>
        {
            if (!processingTaskCompletionSource.Task.IsCompleted)
                return false;

            completionCheckedTaskCompletionSource.TrySetResult();
            return true;
        });

        await HandleNewSequenceAsync(context, sequence, processingTaskCompletionSource.Task);

        processingTaskCompletionSource.SetResult();

        await completionCheckedTaskCompletionSource.Task.WaitAsync(Timeout);
        await context.Incarnation.Dead.WaitAsync(Timeout);
        await sequence.DidNotReceive().AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldNotAbortSequence_WhenProcessingFailsAfterSequenceIsCompleted()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stateCheckedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ISequence sequence = CreateSequence("new", AddToSequenceResult.Success(1));
        sequence.IsNew.Returns(true);
        sequence.IsPending.Returns(_ =>
        {
            if (!processingTaskCompletionSource.Task.IsCompleted)
                return true;

            stateCheckedTaskCompletionSource.TrySetResult();

            return false;
        });

        await HandleNewSequenceAsync(context, sequence, processingTaskCompletionSource.Task);

        // The error is handled with the sequence that is already complete
        processingTaskCompletionSource.SetException(new InvalidOperationException("test"));

        await stateCheckedTaskCompletionSource.Task.WaitAsync(Timeout);
        await context.Incarnation.Dead.WaitAsync(Timeout);
        await sequence.DidNotReceive().AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>());
    }

    private static Task HandleNewSequenceAsync(ConsumerPipelineContext context, ISequence sequence, Task processingTask)
    {
        SequencerConsumerBehavior behavior = new(
            [CreateSequenceReader(context, sequence)],
            Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>());

        return behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.ProcessingTask = processingTask;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);
    }

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    private static ISequenceReader CreateSequenceReader(ConsumerPipelineContext context, ISequence sequence)
    {
        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.CanHandleAsync(context).Returns(true);
        sequenceReader.GetSequenceAsync(context).Returns(sequence);
        return sequenceReader;
    }

    private static ConsumerPipelineContext CreateContextWithSameIncarnation(ConsumerPipelineContext context) =>
        ConsumerPipelineContextHelper.CreateSubstitute(
            sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = context.Incarnation });

    private static ISequence CreateSequence(string sequenceId, AddToSequenceResult addToSequenceResult)
    {
        ISequence sequence = Substitute.For<ISequence>();
        ConfigureSequence(sequence, sequenceId, addToSequenceResult);
        return sequence;
    }

    private static SubstitutableSequence CreateSequenceCompletedByTimeout()
    {
        SubstitutableSequence sequence = Substitute.For<SubstitutableSequence>();
        ConfigureSequence(sequence, "complete", AddToSequenceResult.Failed);
        sequence.IsPending.Returns(false);
        sequence.IsComplete.Returns(true);
        sequence.IsCompletedByTimeout.Returns(true);
        return sequence;
    }

    private static void ConfigureSequence(ISequence sequence, string sequenceId, AddToSequenceResult addToSequenceResult)
    {
        ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute();
        sequence.Context.Returns(sequenceContext);
        sequence.SequenceId.Returns(sequenceId);
        sequence.IsNew.Returns(false);
        sequence.IsPending.Returns(true);
        sequence.AddAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<bool>()).Returns(addToSequenceResult);
    }

    private sealed class CompletableBatchSequence : BatchSequence
    {
        public CompletableBatchSequence(string sequenceId, ConsumerPipelineContext context)
            : base(sequenceId, context)
        {
        }

        public Task CompleteFromTestAsync() => CompleteAsync();
    }

    // Like a custom sequence that pushes each message to the subscribers only once the next one is added
    private sealed class HoldingSequence : Sequence
    {
        public HoldingSequence(string sequenceId, ConsumerPipelineContext context)
            : base(sequenceId, context, false)
        {
        }

        protected override Task<AddToSequenceResult> AddCoreAsync(IInboundEnvelope envelope, bool throwIfUnhandled) =>
            Task.FromResult(AddToSequenceResult.Success(0));
    }
}
