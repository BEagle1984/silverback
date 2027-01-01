// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Util;

namespace Silverback.Messaging.Sequences;

/// <summary>
///     Uses the available implementations of <see cref="ISequenceReader" /> to assign the incoming message to
///     the right sequence.
/// </summary>
/// <remarks>
///     A sequence is a set of messages that are handled as a single unit of work. A sequence could be used to
///     group all chunks belonging to the same source message, all messages belonging to the same data set or
///     to implement batch processing.
/// </remarks>
public abstract class SequencerConsumerBehaviorBase : IConsumerBehavior
{
    private readonly IReadOnlyCollection<ISequenceReader> _sequenceReaders;

    private readonly ISilverbackLogger<SequencerConsumerBehaviorBase> _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SequencerConsumerBehaviorBase" /> class.
    /// </summary>
    /// <param name="sequenceReaders">
    ///     The <see cref="ISequenceReader" /> implementations to be used.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    protected SequencerConsumerBehaviorBase(
        IEnumerable<ISequenceReader> sequenceReaders,
        ISilverbackLogger<SequencerConsumerBehaviorBase> logger)
    {
        _sequenceReaders = [.. Check.NotNull(sequenceReaders).SortBySortIndex()];
        _logger = Check.NotNull(logger);
    }

    /// <inheritdoc cref="ISorted.SortIndex" />
    public abstract int SortIndex { get; }

    /// <inheritdoc cref="IConsumerBehavior.HandleAsync" />
    public virtual async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        ISequenceReader? sequenceReader = await _sequenceReaders
            .FirstOrDefaultAsync(reader => reader.CanHandleAsync(context))
            .ConfigureAwait(false);

        if (sequenceReader == null)
        {
            await BreakPendingSequencesAsync(context).ConfigureAwait(false);
            await next(context, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Store the original envelope in case it is replaced in the GetSequence method (see ChunkSequenceReader)
        IInboundEnvelope originalEnvelope = context.Envelope;

        ISequence? sequence = await AddMessageToSequenceAsync(
                context,
                next,
                sequenceReader,
                originalEnvelope,
                cancellationToken)
            .ConfigureAwait(false);

        await HandleCompletedSequenceAsync(context, sequence).ConfigureAwait(false);
    }

    /// <summary>
    ///     Forwards the new sequence to the next behavior in the pipeline.
    /// </summary>
    /// <param name="context">
    ///     The context that is passed along the behaviors pipeline.
    /// </param>
    /// <param name="next">
    ///     The next behavior in the pipeline.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask PublishSequenceAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken);

    /// <summary>
    ///     When overridden in a derived class awaits for the sequence to be processed by the other twin behavior.
    ///     This is used to have the <see cref="RawSequencerConsumerBehavior" /> wait for the processing by the
    ///     <see cref="SequencerConsumerBehavior" />, so that the behaviors before it get back the control at the end of the sequence only
    ///     once the subscribers returned.
    /// </summary>
    /// <param name="sequence">
    ///     The current sequence.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    protected virtual ValueTask AwaitOtherBehaviorIfNeededAsync(ISequence sequence) => default;

    /// <summary>
    ///     Calls the next behaviors to publish the new sequence. A behavior that waits (e.g. a rate limiter) can return without publishing it
    ///     just because it was canceled: this is handled as if the behavior threw the cancellation, for the sequence to be rolled back and
    ///     consumed again, instead of being skipped or failing as unhandled.
    /// </summary>
    /// <param name="context">
    ///     The context that is passed along the behaviors pipeline.
    /// </param>
    /// <param name="next">
    ///     The next behavior in the pipeline.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    private protected static async Task CallNextAsync(
        ConsumerPipelineContext context,
        ConsumerBehaviorHandler next,
        CancellationToken cancellationToken)
    {
        await next(context, cancellationToken).ConfigureAwait(false);

        if (context.TransactionManager is not ConsumerTransactionManager transactionManager || !transactionManager.IsDroppedAgain())
            return;

        OperationCanceledException cancellation = new(cancellationToken);

        if (StopCancellationHelper.IsStopCancellation(cancellation, context.Incarnation, cancellationToken))
            throw cancellation;
    }

    private protected static bool IsStoppingOrReadingCanceled(ConsumerPipelineContext context, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested || context.SequenceStore is SequenceStore { IsReadingCanceled: true };

    /// <summary>
    ///     Aborts the pending sequences that the message breaks, not being part of any sequence.
    /// </summary>
    /// <param name="context">
    ///     The context of the message.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    private protected virtual ValueTask BreakPendingSequencesAsync(ConsumerPipelineContext context) => default;

    /// <summary>
    ///     Checks whether the message can be added to its sequence, aborting the sequence that the message breaks.
    /// </summary>
    /// <param name="context">
    ///     The context of the message.
    /// </param>
    /// <param name="sequence">
    ///     The sequence that the message belongs to, or an <see cref="IncompleteSequence" /> if its beginning is missing.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the message can be handled, or <c>false</c> if it must be skipped.
    /// </returns>
    private protected virtual ValueTask<bool> TryContinueSequenceAsync(ConsumerPipelineContext context, ISequence sequence) =>
        ValueTask.FromResult(true);

    private static void MonitorProcessingTaskPrematureCompletion(
        ChannelIncarnation incarnation,
        Task processingTask,
        ISequence sequence,
        CancellationToken cancellationToken) =>
        // The token is only used to recognize the cancellation requested by the consumer stop (see StopCancellationHelper), the monitor must
        // run until completion
        incarnation.RunAsync(() => MonitorProcessingTaskAsync(processingTask, sequence, incarnation, cancellationToken)).FireAndForget();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception passed to AbortAsync to be logged and forwarded.")]
    private static async Task MonitorProcessingTaskAsync(
        Task processingTask,
        ISequence sequence,
        ChannelIncarnation incarnation,
        CancellationToken cancellationToken)
    {
        try
        {
            await processingTask.ConfigureAwait(false);

            // Don't consider the enumeration as aborted if the sequence is actually complete (check IsCompleting first, since it's reset
            // only after the state is switched to complete)
            if (sequence.IsCompleting || sequence.IsComplete)
                return;

            // Call AbortAsync to abort the uncompleted sequence to avoid unreleased locks.
            // The reason behind this call here may be counterintuitive, but with
            // SequenceAbortReason.EnumerationAborted a commit is in fact performed.
            await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!sequence.IsPending)
                return;

            await sequence.AbortAsync(
                    StopCancellationHelper.GetSequenceAbortReason(exception, incarnation, cancellationToken),
                    exception)
                .ConfigureAwait(false);
        }
    }

    // The messages join the transaction on their own, except for the ones of a custom sequence that doesn't derive from SequenceBase
    private static ValueTask JoinSequenceTransactionAsync(ISequence sequence, IBrokerMessageIdentifier identifier)
    {
        bool isResolved = sequence.Context.JoinTransaction(identifier);

        if (sequence.IsPending && !sequence.IsCompleting)
            sequence.Context.ExpectInput();

        return isResolved ? sequence.Context.CommitSkippedAsync([identifier]) : ValueTask.CompletedTask;
    }

    // Ignored by the sequence (e.g. filtered or unhandled): not covered by its commit
    private static ValueTask SkipIgnoredMessageAsync(ConsumerPipelineContext context, IBrokerMessageIdentifier identifier)
    {
        IReadOnlyCollection<IBrokerMessageIdentifier> identifiers = context.ChunkedMessage?.BrokerMessageIdentifiers ?? [identifier];
        context.Incarnation.Ledger.Skip(identifiers);

        return context.CommitSkippedAsync(identifiers);
    }

    [SuppressMessage("Critical Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The sequence lookup, creation and abort handling is concurrency-sensitive and is kept in one place to preserve the ordering of its steps.")]
    private async Task<ISequence?> AddMessageToSequenceAsync(
        ConsumerPipelineContext context,
        ConsumerBehaviorHandler next,
        ISequenceReader sequenceReader,
        IInboundEnvelope originalEnvelope,
        CancellationToken cancellationToken)
    {
        ISequence? sequence;
        ISequence? failedSequence = null;
        AddToSequenceResult addToSequenceResult;
        bool isStartingSequence;

        // Loop to handle edge cases where the sequence gets completed (e.g., because of timeout) between the calls to GetSequenceAsync and AddAsync
        do
        {
            sequence = await GetSequenceAsync(context, sequenceReader, failedSequence).ConfigureAwait(false);

            if (sequence == null)
            {
                // Refused by a sequence that was completed in the meantime, and not part of another one
                if (failedSequence != null)
                    await SkipIgnoredMessageAsync(context, originalEnvelope.BrokerMessageIdentifier).ConfigureAwait(false);

                return null;
            }

            Activity.Current?.SetTag(ActivityTagNames.SequenceId, sequence.SequenceId);

            // The consumer may have been stopped (or the reading canceled to roll back or revoke the partition) while the new sequence
            // waited for the previous ones (e.g. by the error policies of the previous batch): don't publish it, since it could be
            // committed past the previous one (or would be processed and then consumed again), but roll back the message, which is
            // consumed again after the restart. The sequence is aborted here, so that the transaction handler handles the cancellation as
            // the stop cancellation (without applying the error policies).
            if (sequence.IsNew && IsStoppingOrReadingCanceled(context, cancellationToken))
            {
                OperationCanceledException stopCancellation = new(cancellationToken);
                await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted, stopCancellation).ConfigureAwait(false);
                throw stopCancellation;
            }

            isStartingSequence = sequence.IsNew;
            await PublishSequenceIfNewAsync(context, next, sequence, cancellationToken).ConfigureAwait(false);

            // End the sequence dropped by a custom behavior before the next message can be added to it, since no subscriber receives it. If the
            // sequence is passed on in background, as the raw ones, it isn't known yet whether the next behaviors drop it.
            if (sequence.IsNew && context.ProcessingTask == null && context.IsDropped)
            {
                await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).ConfigureAwait(false);
                return sequence;
            }

            addToSequenceResult = await sequence.AddAsync(originalEnvelope, context.Envelope.Endpoint.Configuration.ThrowIfUnhandled)
                .ConfigureAwait(false);

            // If the sequence was new, it means it was never handed over to the transaction handler
            // (no message was added to the sequence so far, the timeout elapsed before the sequence
            // was used).
            if (!addToSequenceResult.IsSuccess && sequence.IsNew)
            {
                await context.SequenceStore.RemoveAsync(sequence).ConfigureAwait(false);
                sequence.Dispose();
            }

            // Remove the sequence if it refuses the message again without being aborted (e.g., a custom sequence disposed while still
            // pending), to prevent an endless loop and let the next iteration create a new sequence
            if (addToSequenceResult is { IsSuccess: false, IsAborted: false } && sequence == failedSequence)
                await context.SequenceStore.RemoveAsync(sequence).ConfigureAwait(false);

            failedSequence = addToSequenceResult.IsSuccess ? null : sequence;

            // The message refused by a sequence that was committed on abort (see SequenceBase.AddAsync) is added to a new sequence,
            // unless the consumer is stopping (or the reading was canceled): the new sequence would be aborted by the stop (and could
            // even commit the message without processing it, if the subscribers return without pulling it), while the message is
            // consumed again after the restart (or the rollback)
            if (addToSequenceResult is { IsSuccess: false, IsAborted: false, AbortTask: { } refusingSequenceAbortTask } &&
                IsStoppingOrReadingCanceled(context, cancellationToken))
            {
                await refusingSequenceAbortTask.ConfigureAwait(false);
                return sequence;
            }
        }
        while (addToSequenceResult is { IsSuccess: false, IsAborted: false });

        if (addToSequenceResult.IsAborted)
        {
            // Ensure that the sequence is really aborted before returning, otherwise the TransactionHandlerConsumerBehavior could
            // continue before the abort and miss the exception
            if (addToSequenceResult.AbortTask != null)
                await addToSequenceResult.AbortTask.ConfigureAwait(false);

            // The message shares the outcome of the sequence, even if it wasn't pushed
            await JoinSequenceTransactionAsync(sequence, originalEnvelope.BrokerMessageIdentifier).ConfigureAwait(false);
        }
        else
        {
            // With MQTT, the ignored message that starts the sequence shares its outcome, since the sequence is replayed from it
            bool isSkipped = addToSequenceResult.IsIgnored &&
                             (!isStartingSequence || context.Consumer is ICumulativeCommitConsumer);

            if (isSkipped)
                await SkipIgnoredMessageAsync(context, originalEnvelope.BrokerMessageIdentifier).ConfigureAwait(false);
            else if (sequence is not ISequenceImplementation || addToSequenceResult.PushedStreamsCount == 0)
                await JoinSequenceTransactionAsync(sequence, originalEnvelope.BrokerMessageIdentifier).ConfigureAwait(false);

            _logger.LogMessageAddedToSequence(context.Envelope, sequence);
        }

        return sequence;
    }

    private async Task HandleCompletedSequenceAsync(ConsumerPipelineContext context, ISequence? sequence)
    {
        if (sequence is not { IsComplete: true })
            return;

        await AwaitOtherBehaviorIfNeededAsync(sequence).ConfigureAwait(false);

        context.SetIsSequenceEnd();

        _logger.LogSequenceCompleted(sequence);
    }

    private async Task<ISequence?> GetSequenceAsync(
        ConsumerPipelineContext context,
        ISequenceReader sequenceReader,
        ISequence? refusingSequence)
    {
        ISequence sequence = await sequenceReader.GetSequenceAsync(context).ConfigureAwait(false);

        // The sequence might have been completed (e.g. by its timeout) while the reader was looking it up: ask again, since the message might
        // start another one
        if (sequence is IncompleteSequence)
            sequence = await sequenceReader.GetSequenceAsync(context).ConfigureAwait(false);

        if (!await TryContinueSequenceAsync(context, sequence).ConfigureAwait(false))
            return null;

        if (sequence.IsComplete && sequence is not BatchSequence)
        {
            // Completed after the reader returned it the first time: the message isn't part of another sequence
            if (sequence == refusingSequence)
            {
                _logger.LogIncompleteSequenceSkipped(sequence);
                return null;
            }

            // The message belongs to a complete sequence (e.g. a duplicated chunk): skip it. A batch, or a sequence completed by its
            // timeout, refuses the message instead, and the reader looks for the next one.
            if (sequence is not ISequenceImplementation { IsCompletedByTimeout: true })
                return null;
        }

        if (sequence is IncompleteSequence)
        {
            _logger.LogIncompleteSequenceSkipped(sequence);
            return null;
        }

        context.SetSequence(sequence, sequence.IsNew);

        return sequence;
    }

    private async Task PublishSequenceIfNewAsync(
        ConsumerPipelineContext context,
        ConsumerBehaviorHandler next,
        ISequence sequence,
        CancellationToken cancellationToken)
    {
        if (!sequence.IsNew)
            return;

        await PublishSequenceAsync(context, next, cancellationToken).ConfigureAwait(false);

        if (context.ProcessingTask != null)
            MonitorProcessingTaskPrematureCompletion(context.Incarnation, context.ProcessingTask, sequence, cancellationToken);

        _logger.LogSequenceStarted(sequence);
    }
}
