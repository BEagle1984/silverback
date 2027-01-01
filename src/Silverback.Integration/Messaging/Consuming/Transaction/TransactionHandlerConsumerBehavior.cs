// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.Transaction;

/// <summary>
///     Handles the consumer transaction and applies the error policies.
/// </summary>
public class TransactionHandlerConsumerBehavior : IConsumerBehavior
{
    private readonly ISilverbackLogger<TransactionHandlerConsumerBehavior> _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="TransactionHandlerConsumerBehavior" /> class.
    /// </summary>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger{TCategoryName}" />.
    /// </param>
    public TransactionHandlerConsumerBehavior(ISilverbackLogger<TransactionHandlerConsumerBehavior> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc cref="ISorted.SortIndex" />
    public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.TransactionHandler;

    /// <inheritdoc cref="IConsumerBehavior.HandleAsync" />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Handled according to the error policies or rethrown")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Exception rethrown by the Subscribe method")]
    public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        Exception? pipelineException = null;

        try
        {
            IServiceScope scope = context.ServiceProvider.CreateScope();
            context.ReplaceServiceScope(scope);
            context.TransactionManager = new ConsumerTransactionManager(
                context,
                context.ServiceProvider.GetRequiredService<ISilverbackLogger<ConsumerTransactionManager>>(),
                cancellationToken);
            context.SilverbackContext.SetConsumerPipelineContext(context);

            _logger.LogProcessing(context.Envelope);

            await next(context, cancellationToken).ConfigureAwait(false);

            if (context.BufferedChunk != null)
            {
                BufferChunk(context, context.BufferedChunk);
                return;
            }
        }
        catch (Exception exception)
        {
            // Not added to its message: the failed chunk is handled alone
            context.BufferedChunk = null;
            pipelineException = exception;
        }

        if (context.ChunkedMessage is not { } chunkedMessage)
        {
            await HandleOutcomeAsync(context, pipelineException, cancellationToken).ConfigureAwait(false);

            // The error policies skipped or moved the message, which might have failed before breaking the incomplete one
            if (pipelineException != null && context.TransactionManager is not ConsumerTransactionManager { IsConsumerRolledBack: true })
                await RawSequencerConsumerBehavior.BreakIncompleteMessageAsync(context).ConfigureAwait(false);

            return;
        }

        // The last chunk completed the message, which is processed in the context of its first chunk
        using (context)
        {
            await chunkedMessage.RunAsync(() => HandleOutcomeAsync(chunkedMessage.Context, pipelineException, cancellationToken))
                .ConfigureAwait(false);
        }
    }

    // The chunk is neither committed nor rolled back until its message is complete or skipped. The context is disposed before adding the
    // chunk, which must be left out if that fails.
    private static void BufferChunk(ConsumerPipelineContext context, BufferedChunk chunk)
    {
        if (context != chunk.Message?.Context)
            context.Dispose();

        if (chunk.Message == null)
            return;

        if (context == chunk.Message.Context)
            context.Incarnation.ChunkedMessages.Add(chunk.Message);

        chunk.Message.Add(chunk, context.Envelope.BrokerMessageIdentifier);
        chunk.Message.Context.ExpectInput();
    }

    // The transaction of the message that doesn't belong to a sequence and is discarded before being published (e.g., a duplicated chunk or
    // a chunk of an incomplete sequence, skipped by the sequencer) isn't committed while other sequences are pending or unresolved (e.g., a
    // batch), as when the error policies skip a message (see ConsumerTransactionManager.RollbackCoreAsync). With MQTT, the message must be
    // acknowledged anyway, since nothing else would acknowledge it.
    private static bool CanCommit(ConsumerPipelineContext context, ConsumerTransactionManager transactionManager) =>
        context.IsPublished ||
        context.Consumer is not ICumulativeCommitConsumer ||
        transactionManager.CanCommitUnprocessedMessage();

    // Check IsCompleting first, since it's reset only after the state is switched to complete. If the incarnation was repositioned in the
    // meantime, the completion in progress leaves the sequence pending.
    private static bool IsCompletingOrComplete(ISequence sequence) =>
        sequence.IsCompleting && !sequence.Context.Incarnation.IsRepositioned || sequence.IsComplete;

    // When streaming, the exception might come from the unbounded sequence processing: rely on its abort reason, like for the other
    // sequences, since the token might have been canceled in the meantime by a stop that didn't cause the exception. Rely on the token
    // and on the incarnation for the exceptions thrown by the rest of the pipeline (e.g., by the other subscribers or by the early exit
    // handling, which rolls back the message when the consumer is stopping), as for the messages that aren't streamed.
    private static bool IsStopCancellation(ConsumerPipelineContext context, Exception exception, CancellationToken cancellationToken) =>
        context.UnboundedSequence is { AbortReason: not SequenceAbortReason.None } unboundedSequence &&
        exception == unboundedSequence.AbortException
            ? StopCancellationHelper.IsStopCancellation(exception, unboundedSequence)
            : StopCancellationHelper.IsStopCancellation(exception, context, cancellationToken);

    // The unbounded sequence abort applied the error policies already, because the subscriber failed while no message was being added:
    // the message added afterwards just rolls back and stops the consumer
    private static bool IsHandledByUnboundedSequenceAbort(ConsumerPipelineContext context, Exception exception) =>
        context.UnboundedSequence is UnboundedSequence { IsErrorHandledByAbort: true } unboundedSequence &&
        exception == unboundedSequence.AbortException;

    // The exception is the one thrown by the pipeline, if any. The context is the one of the message, which isn't necessarily the one that the
    // pipeline was called with (see BufferedChunkedMessage).
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Handled according to the error policies or rethrown")]
    private async Task HandleOutcomeAsync(ConsumerPipelineContext context, Exception? pipelineException, CancellationToken cancellationToken)
    {
        bool isSequenceProcessingAwaiterStarted = false;
        Exception? exception = pipelineException;

        if (exception == null)
        {
            try
            {
                if (context.Sequence == null)
                {
                    await CommitAndDisposeAsync(context).ConfigureAwait(false);
                }
                else
                {
                    if (context.IsSequenceStart)
                    {
                        StartSequenceProcessingAwaiter(context, cancellationToken);
                        isSequenceProcessingAwaiterStarted = true;
                    }

                    await AwaitProcessedIfNecessaryAsync(context).ConfigureAwait(false);
                }

                return;
            }
            catch (Exception commitException)
            {
                exception = commitException;
            }
        }

        if (!await HandleFailureAsync(context, exception, isSequenceProcessingAwaiterStarted, cancellationToken).ConfigureAwait(false))
            ExceptionDispatchInfo.Throw(exception);
    }

    private async Task CommitAndDisposeAsync(ConsumerPipelineContext context)
    {
        // Always the one that was created by this behavior
        ConsumerTransactionManager transactionManager = (ConsumerTransactionManager)context.TransactionManager;

        if (transactionManager.IsDroppedAgain())
        {
            context.ReportOutcome(DeliveryOutcome.Released);
        }
        else if (CanCommit(context, transactionManager))
        {
            LogIfDropped(context);
            await transactionManager.CommitAsync().ConfigureAwait(false);
        }
        else if (transactionManager.IsSkippedAgain())
        {
            // Discarded again
            context.ReportOutcome(DeliveryOutcome.Released);
        }
        else
        {
            LogIfDropped(context);
            context.ReportOutcome(DeliveryOutcome.Skipped);
            await context.CommitSkippedAsync(context.GetCommitIdentifiers()).ConfigureAwait(false);
        }

        context.Dispose();
    }

    private void LogIfDropped(ConsumerPipelineContext context)
    {
        if (context.IsDropped)
            _logger.LogDroppedMessageSkipped(context.Consumer, context.Envelope.BrokerMessageIdentifier);
    }

    // Returns false if the failure couldn't be handled and must be rethrown
    private async Task<bool> HandleFailureAsync(
        ConsumerPipelineContext context,
        Exception exception,
        bool isSequenceProcessingAwaiterStarted,
        CancellationToken cancellationToken)
    {
        // Sequence errors are handled in AwaitSequenceProcessingAsync, just await the rollback and rethrow
        // (-> if the exception bubbled up till this point, it's because it failed to be handled, and it's safer to stop the consumer)
        if (context.Sequence != null)
        {
            return await HandleSequenceExceptionAsync(
                    context,
                    context.Sequence,
                    exception,
                    isSequenceProcessingAwaiterStarted,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // The cancellation requested by the consumer stop or by the end of the incarnation isn't a processing failure: roll back without
        // applying the error policies
        if (IsStopCancellation(context, exception, cancellationToken))
        {
            await RollbackStopCancellationAsync(context, exception).ConfigureAwait(false);
            return true;
        }

        return await HandleExceptionAsync(context, exception).ConfigureAwait(false);
    }

    private async Task AwaitProcessedIfNecessaryAsync(ConsumerPipelineContext context)
    {
        // At the end of the sequence (or when the processing task exits prematurely), ensure that the
        // commit was performed or the error policies were applied before continuing
        if (context.IsSequenceEnd || context.GetRequiredSequence().IsAborted)
        {
            _logger.LogSequenceEndedAwaitingProcessingTask(context.Envelope);

            try
            {
                await context.GetRequiredSequence().AwaitProcessingAsync(true).ConfigureAwait(false);
            }
            finally
            {
                _logger.LogSequenceEndedProcessingTaskCompleted(context.Envelope);
            }
        }

        // The processing take place in the context of the first element, and we can therefore dispose the further contexts immediately
        if (!context.IsSequenceStart)
            context.Dispose();
    }

    // The token is only used to recognize the cancellation requested by the consumer stop (see StopCancellationHelper), the awaiter must run
    // until completion
    private void StartSequenceProcessingAwaiter(ConsumerPipelineContext context, CancellationToken cancellationToken)
    {
        Task? processingTask = context.ProcessingTask;
        ISequence sequence = context.GetRequiredSequence();
        context.Incarnation.RunAsync(() => AwaitSequenceProcessingAsync(sequence, processingTask, cancellationToken)).FireAndForget();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception passed to AbortAsync")]
    private async Task AwaitSequenceProcessingAsync(ISequence sequence, Task? processingTask, CancellationToken cancellationToken)
    {
        ConsumerPipelineContext context = sequence.Context;

        try
        {
            if (processingTask != null)
            {
                _logger.LogSequenceProcessingTaskAwaiting(context.Envelope, sequence);

                await processingTask.ConfigureAwait(false);

                _logger.LogSequenceProcessingTaskAwaited(context.Envelope, sequence);
            }

            LogSequenceCompletedTrace(context, sequence);

            if (IsCompletingOrComplete(sequence) && !sequence.IsAborted)
            {
                LogIfDropped(context);
                await context.TransactionManager.CommitAsync().ConfigureAwait(false);

                if (sequence is ISequenceImplementation sequenceImpl)
                    sequenceImpl.NotifyProcessingCompleted();
            }
            else
            {
                // The subscriber stopped enumerating before the end of the sequence, or the sequence is being aborted (e.g., by its max
                // wait time, elapsed after the subscriber returned, see SequenceBase.CompleteAsync): abort it as the
                // SequencerConsumerBehaviorBase does, or await the abort already in progress, instead of committing directly. This waits
                // for the pending add, to commit the message being pushed when the enumeration stopped as well. The abort also commits, or
                // handles the failure of the commit, and notifies the processing completion.
                await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).ConfigureAwait(false);

                // Not rolled back to be consumed again
                if (sequence.AbortReason == SequenceAbortReason.EnumerationAborted)
                    LogIfDropped(context);
            }
        }
        catch (Exception exception)
        {
            await sequence.AbortAsync(StopCancellationHelper.GetSequenceAbortReason(exception, context, cancellationToken), exception)
                .ConfigureAwait(false);
        }
        finally
        {
            sequence.Dispose();
        }
    }

    private void LogSequenceCompletedTrace(ConsumerPipelineContext context, ISequence sequence)
    {
        if (sequence.IsPending)
            _logger.LogSequenceStillPending(context.Envelope, sequence, context.ProcessingTask);
        else
            _logger.LogSequenceProcessingCompleted(context.Envelope, sequence);
    }

    private async Task<bool> HandleSequenceExceptionAsync(
        ConsumerPipelineContext context,
        ISequence sequence,
        Exception exception,
        bool isSequenceProcessingAwaiterStarted,
        CancellationToken cancellationToken)
    {
        SequenceAbortReason abortReason = StopCancellationHelper.GetSequenceAbortReason(exception, context, cancellationToken);
        await sequence.AbortAsync(abortReason, exception).ConfigureAwait(false);

        if (sequence.Length > 0)
        {
            _logger.LogSequenceProcessingAwaitingBeforeRethrow(context.Envelope);
            await sequence.AwaitProcessingAsync(false).ConfigureAwait(false);
        }

        // The cancellation requested by the consumer stop or by the end of the incarnation isn't a processing failure: the sequence was
        // rolled back without applying the error policies. Rely on the abort reason, since the error policies applied by the abort might
        // have stopped the consumer, canceling the token in the meantime.
        bool isStopCancellation = StopCancellationHelper.IsStopCancellation(exception, sequence);

        // The processing takes place in the context of the first element, which is disposed with the sequence by the awaiter:
        // start it now if the sequence start failed, not to leak the sequence whether the exception is rethrown or not
        if (context.IsSequenceStart && !isSequenceProcessingAwaiterStarted)
            StartSequenceProcessingAwaiter(context, cancellationToken);

        if (!isStopCancellation)
            return false;

        // Rolled back to be consumed again
        if (!context.IsSequenceStart)
            context.Dispose();

        return true;
    }

    private async Task RollbackStopCancellationAsync(ConsumerPipelineContext context, Exception exception)
    {
        _logger.LogProcessingCanceledByConsumerStop(context.Envelope, exception);

        try
        {
            // The consumer (or its channel) is already being stopped: just roll back, so that the message is consumed again
            await context.TransactionManager.RollbackAsync(exception, stopConsuming: false).ConfigureAwait(false);
        }
        finally
        {
            context.Dispose();
        }
    }

    // Called only for the messages that don't belong to a sequence: the sequence failures are handled by HandleSequenceExceptionAsync
    private async Task<bool> HandleExceptionAsync(ConsumerPipelineContext context, Exception exception)
    {
        _logger.LogProcessingError(context.Envelope, exception);

        try
        {
            // The commit of the message might have failed after the consumer was committed (e.g., a Committed handler threw): the
            // transaction can't be rolled back anymore then, so the error policies aren't applied and the consumer is just stopped, as for
            // a sequence whose commit fails after the consumer was committed (see SequenceBase)
            bool handled = !IsHandledByUnboundedSequenceAbort(context, exception) &&
                           await ErrorPoliciesHelper.ApplyErrorPoliciesAsync(context, exception, isStopIfRollbackPrevented: true)
                               .ConfigureAwait(false);

            if (!handled)
                await ErrorPoliciesHelper.RollbackOrStopConsumerAsync(context, exception).ConfigureAwait(false);

            return handled;
        }
        finally
        {
            context.Dispose();
        }
    }
}
