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

        // Store the previous sequence since it must be added to the new one (e.g. ChunkSequence into BatchSequence)
        ISequence? previousSequence = context.Sequence;

        ISequence? sequence = await AddMessageToSequenceAsync(
                context,
                next,
                sequenceReader,
                originalEnvelope,
                previousSequence,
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
    ///     <see cref="SequencerConsumerBehavior" /> and it's needed to be able to properly determine the sequence
    ///     end in the case where a ChunkSequence is added into another sequence (e.g. BatchSequence).
    /// </summary>
    /// <param name="sequence">
    ///     The current sequence.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    protected virtual ValueTask AwaitOtherBehaviorIfNeededAsync(ISequence sequence) => default;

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
        CancellationToken cancellationToken)
    {
        if (sequence.ParentSequence != null)
            return;

        // The token is only used to recognize the cancellation requested by the consumer stop (see StopCancellationHelper), the monitor must
        // run until completion
        incarnation.RunAsync(() => MonitorProcessingTaskAsync(processingTask, sequence, incarnation, cancellationToken)).FireAndForget();
    }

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

            // Abort only parent sequences
            if (sequence.ParentSequence != null)
                return;

            // Don't consider the enumeration as aborted if the sequence is actually complete (check IsCompleting first, since it's reset
            // only after the state is switched to complete). Its child sequences still pending (e.g., a binary message that the subscriber
            // didn't read to the end) are aborted with it instead, since the push of their next message would otherwise wait forever,
            // while the pipeline of the message being pushed is the one that completes and commits the sequence, if it started it. The
            // message being added to the sequence is awaited first, since it may be refused, unlinking its child sequence (see
            // SequenceBase).
            if (sequence.IsCompleting || sequence.IsComplete)
            {
                if (sequence is ISequenceImplementation sequenceImplementation)
                    await sequenceImplementation.AbortPendingChildSequencesAsync().ConfigureAwait(false);

                return;
            }

            // Call AbortAsync to abort the uncompleted sequence to avoid unreleased locks.
            // The reason behind this call here may be counterintuitive, but with
            // SequenceAbortReason.EnumerationAborted a commit is in fact performed.
            await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!sequence.IsPending || sequence.ParentSequence != null)
                return;

            await sequence.AbortAsync(
                    StopCancellationHelper.GetSequenceAbortReason(exception, incarnation, cancellationToken),
                    exception)
                .ConfigureAwait(false);
        }
    }

    // The previous sequence (e.g. the chunk sequence of a chunked message) is completed with the sequence it's added to (e.g. the batch).
    // When the message is left out (by the stop or by the aborted sequence that refused it), abort it like the stop aborts the pending
    // sequences, rolling it back, since it may be complete already and nothing else would remove it from the store or complete its
    // processing, which the stop and the rollback await.
    private static async Task AbortPreviousSequenceIfNotAddedAsync(ISequence? previousSequence, Exception? exception)
    {
        if (previousSequence is { ParentSequence: null })
            await previousSequence.AbortAsync(SequenceAbortReason.ConsumerAborted, exception).ConfigureAwait(false);
    }

    // The stop aborts the parents of the pending child sequences as soon as the reading is canceled, since the reader may be blocked
    // pushing the next message to a child sequence that nothing reads anymore (e.g., the next chunk of a binary message that the subscriber
    // of the batch skipped), see SequenceEnumerableExtensions.AbortParentsOfPendingSequencesAsync. The previous sequence linked to this one
    // after the stop took its snapshot (e.g., while the message was being deserialized) isn't covered: abort this sequence like the stop
    // would, aborting the previous sequence with it. Checked after linking, with a full fence, so that either this check sees the reading
    // canceled or the snapshot of the stop sees the link. A sequence being completed isn't aborted: its pending child sequences are aborted
    // once its subscribers returned (see MonitorProcessingTaskAsync).
    private static async Task AbortIfPendingSequenceLinkedWhileStoppingAsync(
        ConsumerPipelineContext context,
        ISequence sequence,
        ISequence? previousSequence,
        CancellationToken cancellationToken)
    {
        if (previousSequence == null || previousSequence == sequence || previousSequence.ParentSequence != sequence)
            return;

        Interlocked.MemoryBarrier();

        if (previousSequence.IsPending && sequence is { IsPending: true, IsCompleting: false } &&
            IsStoppingOrReadingCanceled(context, cancellationToken))
        {
            await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).ConfigureAwait(false);
        }
    }

    [SuppressMessage("Critical Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The sequence lookup, creation and abort handling is concurrency-sensitive and is kept in one place to preserve the ordering of its steps.")]
    private async Task<ISequence?> AddMessageToSequenceAsync(
        ConsumerPipelineContext context,
        ConsumerBehaviorHandler next,
        ISequenceReader sequenceReader,
        IInboundEnvelope originalEnvelope,
        ISequence? previousSequence,
        CancellationToken cancellationToken)
    {
        ISequence? sequence;
        ISequence? failedSequence = null;
        AddToSequenceResult addToSequenceResult;

        // Loop to handle edge cases where the sequence gets completed (e.g., because of timeout) between the calls to GetSequenceAsync and AddAsync
        do
        {
            sequence = await GetSequenceAsync(context, sequenceReader).ConfigureAwait(false);

            if (sequence == null)
                return null;

            Activity.Current?.SetTag(ActivityTagNames.SequenceId, sequence.SequenceId);

            // The consumer may have been stopped (or the reading canceled to roll back or revoke the partition) while the new sequence
            // waited for the previous ones (e.g. by the error policies of the previous batch): don't publish it, since it could be
            // committed past the previous one (or would be processed and then consumed again), but roll back the message, which is
            // consumed again after the restart. The sequence is aborted here, since the stop cancellation doesn't necessarily reach the
            // transaction handler of its context (e.g. when the message is chunked), which handles the cancellation of the sequence
            // aborted by the consumer as the stop cancellation (without applying the error policies).
            if (sequence.IsNew && IsStoppingOrReadingCanceled(context, cancellationToken))
            {
                OperationCanceledException stopCancellation = new(cancellationToken);
                await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted, stopCancellation).ConfigureAwait(false);
                await AbortPreviousSequenceIfNotAddedAsync(previousSequence, stopCancellation).ConfigureAwait(false);
                throw stopCancellation;
            }

            await PublishSequenceIfNewAsync(context, next, sequence, cancellationToken).ConfigureAwait(false);

            addToSequenceResult = await sequence.AddAsync(
                    originalEnvelope,
                    previousSequence,
                    context.Envelope.Endpoint.Configuration.ThrowIfUnhandled)
                .ConfigureAwait(false);

            // If the sequence was new, it means it was never handed over to the transaction handler
            // (no message was added to the sequence so far, the timeout elapsed before the sequence
            // was used).
            // A child sequence is disposed by its parent instead (e.g., the chunk sequence of a binary message aborted with the batch it
            // was added to), with which it may share the context.
            if (!addToSequenceResult.IsSuccess && sequence.IsNew)
            {
                await context.SequenceStore.RemoveAsync(sequence.SequenceId).ConfigureAwait(false);

                if (sequence.ParentSequence == null)
                    sequence.Dispose();
            }

            // Remove the sequence if it refuses the message again without being aborted (e.g., a child sequence disposed by its parent
            // while still pending), to prevent an endless loop and let the next iteration create a new sequence
            if (addToSequenceResult is { IsSuccess: false, IsAborted: false } && sequence == failedSequence)
                await context.SequenceStore.RemoveAsync(sequence.SequenceId).ConfigureAwait(false);

            failedSequence = addToSequenceResult.IsSuccess ? null : sequence;

            // The message refused by a sequence that was committed on abort (see SequenceBase.AddAsync) is added to a new sequence,
            // unless the consumer is stopping (or the reading was canceled): the new sequence would be aborted by the stop (and could
            // even commit the message without processing it, if the subscribers return without pulling it), while the message is
            // consumed again after the restart (or the rollback)
            if (addToSequenceResult is { IsSuccess: false, IsAborted: false, AbortTask: { } refusingSequenceAbortTask } &&
                IsStoppingOrReadingCanceled(context, cancellationToken))
            {
                await refusingSequenceAbortTask.ConfigureAwait(false);
                await AbortPreviousSequenceIfNotAddedAsync(previousSequence, new OperationCanceledException(cancellationToken))
                    .ConfigureAwait(false);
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

            // The message is rolled back with the aborted sequence, which it didn't join (e.g. refused because of the timeout or because
            // the sequence was aborted after being found pending)
            await AbortPreviousSequenceIfNotAddedAsync(previousSequence, sequence.AbortException).ConfigureAwait(false);
        }
        else
        {
            _logger.LogMessageAddedToSequence(context.Envelope, sequence);

            await AbortIfPendingSequenceLinkedWhileStoppingAsync(context, sequence, previousSequence, cancellationToken).ConfigureAwait(false);
        }

        return sequence;
    }

    private async Task HandleCompletedSequenceAsync(ConsumerPipelineContext context, ISequence? sequence)
    {
        if (sequence is not { IsComplete: true })
            return;

        await AwaitOtherBehaviorIfNeededAsync(sequence).ConfigureAwait(false);

        // Mark the envelope as the end of the sequence only if the sequence wasn't swapped (e.g. chunk -> batch)
        if (sequence.Context.Sequence == null || sequence == sequence.Context.Sequence ||
            sequence.Context.Sequence.IsCompleting || sequence.Context.Sequence.IsComplete)
        {
            context.SetIsSequenceEnd();
        }

        _logger.LogSequenceCompleted(sequence);
    }

    private async Task<ISequence?> GetSequenceAsync(ConsumerPipelineContext context, ISequenceReader sequenceReader)
    {
        ISequence sequence = await sequenceReader.GetSequenceAsync(context).ConfigureAwait(false);

        if (!await TryContinueSequenceAsync(context, sequence).ConfigureAwait(false))
            return null;

        // The message belongs to a complete sequence (e.g. a duplicated chunk): skip it. A batch is instead complete only if it was
        // completed (e.g. by its max wait time) after the reader returned it: the message is refused and added to the next batch.
        if (sequence.IsComplete && sequence is not BatchSequence)
            return null;

        if (sequence is IncompleteSequence incompleteSequence)
        {
            _logger.LogIncompleteSequenceSkipped(incompleteSequence);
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
