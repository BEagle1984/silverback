// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Sequences;

namespace Silverback.Messaging.Consuming;

/// <summary>
///     Recognizes the cancellation of the processing requested by the consumer stop, or by the end of the channel incarnation (e.g. because
///     the partition is being revoked), which is not a processing failure: the token passed to the pipeline is canceled when the consumer is
///     stopped or the partition is sought, but not when the channel ends for another reason, and the sequences being read are aborted. The
///     subscriber interrupted by them throws an <see cref="OperationCanceledException" />, which is wrapped in an
///     <see cref="AggregateException" /> when thrown by the subscribers invoked in parallel or by an asynchronous handler of the
///     <see cref="IConsumerTransactionManager" /> events.
/// </summary>
internal static class StopCancellationHelper
{
    /// <summary>
    ///     Checks whether the exception is the cancellation requested by the consumer stop or by the end of the incarnation.
    /// </summary>
    /// <param name="exception">
    ///     The exception thrown by the processing.
    /// </param>
    /// <param name="incarnation">
    ///     The <see cref="ChannelIncarnation" /> that the processing belongs to.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token passed to the consumer pipeline.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the processing was canceled by the consumer stop or by the end of the incarnation, otherwise <c>false</c>.
    /// </returns>
    public static bool IsStopCancellation(Exception exception, ChannelIncarnation incarnation, CancellationToken cancellationToken) =>
        IsCancellation(exception) && (cancellationToken.IsCancellationRequested || incarnation.IsEnding);

    /// <summary>
    ///     Checks whether the exception, thrown by the processing or by the commit, is the cancellation requested by the consumer stop or by
    ///     the end of the incarnation.
    /// </summary>
    /// <remarks>
    ///     The end of the incarnation rolls the messages back to consume them again. Once they are committed there is nothing left to roll
    ///     back, and the exception (e.g. thrown by a handler of the <see cref="IConsumerTransactionManager.Committed" /> event) is a failure.
    ///     Only the unwrapped cancellation thrown while the consumer is stopping is still ignored.
    /// </remarks>
    /// <param name="exception">
    ///     The exception thrown by the processing or by the commit.
    /// </param>
    /// <param name="context">
    ///     The context that owns the transaction.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token passed to the consumer pipeline.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the processing was canceled by the consumer stop or by the end of the incarnation, otherwise <c>false</c>.
    /// </returns>
    public static bool IsStopCancellation(Exception exception, ConsumerPipelineContext context, CancellationToken cancellationToken) =>
        IsStopCancellation(exception, context.Incarnation, cancellationToken) &&
        (!context.IsRollbackPrevented || cancellationToken.IsCancellationRequested && exception is OperationCanceledException);

    /// <summary>
    ///     Checks whether the exception is the cancellation requested by the consumer stop or by the end of the incarnation, according to
    ///     the reason why the sequence was aborted.
    /// </summary>
    /// <remarks>
    ///     The abort reason is determined when the exception is first caught (see
    ///     <see cref="GetSequenceAbortReason(Exception, ConsumerPipelineContext, CancellationToken)" />). Checking the token afterwards
    ///     isn't reliable, since the error policies applied by the abort might have stopped the consumer in the meantime, canceling the
    ///     token.
    /// </remarks>
    /// <param name="exception">
    ///     The exception thrown by the processing.
    /// </param>
    /// <param name="abortedSequence">
    ///     The aborted <see cref="ISequence" /> that the message belongs or was pushed to.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the processing was canceled by the consumer stop or by the end of the incarnation, otherwise <c>false</c>.
    /// </returns>
    public static bool IsStopCancellation(Exception exception, ISequence abortedSequence) =>
        IsCancellation(exception) && abortedSequence.AbortReason == SequenceAbortReason.ConsumerAborted;

    /// <summary>
    ///     Gets the reason to abort the sequence whose processing threw: the cancellation requested by the consumer stop or by the end of
    ///     the incarnation rolls the sequence back, as when the consumer aborts it, instead of applying the error policies.
    /// </summary>
    /// <param name="exception">
    ///     The exception thrown by the processing.
    /// </param>
    /// <param name="incarnation">
    ///     The <see cref="ChannelIncarnation" /> that the sequence belongs to.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token passed to the consumer pipeline.
    /// </param>
    /// <returns>
    ///     The <see cref="SequenceAbortReason" />.
    /// </returns>
    public static SequenceAbortReason GetSequenceAbortReason(
        Exception exception,
        ChannelIncarnation incarnation,
        CancellationToken cancellationToken) =>
        IsStopCancellation(exception, incarnation, cancellationToken) ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.Error;

    /// <summary>
    ///     Gets the reason to abort the sequence whose processing or commit threw, considering whether its messages were already committed
    ///     (see <see cref="IsStopCancellation(Exception, ConsumerPipelineContext, CancellationToken)" />).
    /// </summary>
    /// <param name="exception">
    ///     The exception thrown by the processing or by the commit.
    /// </param>
    /// <param name="context">
    ///     The context that owns the transaction.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token passed to the consumer pipeline.
    /// </param>
    /// <returns>
    ///     The <see cref="SequenceAbortReason" />.
    /// </returns>
    public static SequenceAbortReason GetSequenceAbortReason(
        Exception exception,
        ConsumerPipelineContext context,
        CancellationToken cancellationToken) =>
        IsStopCancellation(exception, context, cancellationToken) ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.Error;

    /// <summary>
    ///     Checks whether the exception is a cancellation: an <see cref="OperationCanceledException" />, or an
    ///     <see cref="AggregateException" /> that contains nothing else.
    /// </summary>
    /// <param name="exception">
    ///     The exception.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the exception is a cancellation, otherwise <c>false</c>.
    /// </returns>
    public static bool IsCancellation(Exception exception) =>
        exception is OperationCanceledException ||
        exception is AggregateException aggregateException &&
        aggregateException.Flatten().InnerExceptions is { Count: > 0 } innerExceptions &&
        innerExceptions.All(innerException => innerException is OperationCanceledException);
}
