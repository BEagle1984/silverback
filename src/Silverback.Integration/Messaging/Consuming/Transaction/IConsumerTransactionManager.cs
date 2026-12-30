// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;

namespace Silverback.Messaging.Consuming.Transaction;

/// <summary>
///     Handles the consumer transaction.
/// </summary>
public interface IConsumerTransactionManager
{
    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired before the consumer is committed.
    /// </summary>
    /// <remarks>
    ///     It isn't fired when the consumer is committed by the rollback, without processing the message (see <see cref="Skipping" />). It's
    ///     fired instead for a chunk that is discarded on its own, e.g. one received without the first one or in place of a missing one.
    /// </remarks>
    AsyncEvent<ConsumerPipelineContext> Committing { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is after the consumer is committed.
    /// </summary>
    /// <remarks>
    ///     With MQTT, it isn't fired if the messages are processed again because a previous one was rolled back in the meantime. The
    ///     messages can still be waiting to be acknowledged when it's fired, since they are acknowledged in the order they were received.
    /// </remarks>
    AsyncEvent<ConsumerPipelineContext> Committed { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is before the consumer is aborted.
    /// </summary>
    AsyncEvent<ConsumerPipelineContext> Aborting { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is after the consumer is aborted.
    /// </summary>
    AsyncEvent<ConsumerPipelineContext> Aborted { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the rollback commits the consumer without processing the message,
    ///     for example when the message is skipped or moved by the error policies or when an incomplete sequence is aborted.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         It's fired right before the consumer is committed (after <see cref="Aborting" /> and before <see cref="Aborted" />) and
    ///         not if the message is consumed again, because the consumer is stopping or, with Kafka, the partition was sought or lost, or
    ///         is being revoked. It isn't fired either when other sequences are pending or still being processed or, with Kafka, the
    ///         messages of the partition are being rolled back, even though the skipped message is committed (with Kafka, as soon as the
    ///         previous ones are). With MQTT, it's always fired for a sequence (e.g. a batch) or an incomplete chunked message, and for a
    ///         complete chunked message unless the consumer is stopping. <see cref="Committing" /> and <see cref="Committed" /> are never
    ///         fired for a skipped message.
    ///     </para>
    ///     <para>
    ///         With MQTT, the event is also fired if a previous message was rolled back in the meantime: nothing is committed then, and the
    ///         message is processed again.
    ///     </para>
    ///     <para>
    ///         The transaction failed: the handlers must not rely on the storage transaction enlisted by the subscribers, which is
    ///         rolled back. An exception thrown by a handler fails the rollback and the consumer isn't committed. With Kafka, the messages
    ///         of an incomplete sequence whose timeout elapsed count as skipped nevertheless.
    ///     </para>
    /// </remarks>
    AsyncEvent<ConsumerPipelineContext> Skipping { get; }

    /// <summary>
    ///     Commits the transaction.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The transaction was already aborted (or is being aborted).
    /// </exception>
    Task CommitAsync();

    /// <summary>
    ///     Aborts the transaction and causes the uncommitted changes to be rolled back.
    /// </summary>
    /// <param name="exception">
    ///     The exception that caused the rollback.
    /// </param>
    /// <param name="commitConsumer">
    ///     A value indicating whether the consumer have to be committed anyway. This depends on the error policy
    ///     being applied.
    /// </param>
    /// <param name="throwIfAlreadyCommitted">
    ///     A value indicating whether an exception must be thrown if the transaction was already committed.
    /// </param>
    /// <param name="stopConsuming">
    ///     A value indicating whether the consumer must be stopped.
    /// </param>
    /// <returns>
    ///     A <see cref="Task{TResult}" /> representing the asynchronous operation. The task result contains a
    ///     value indicating whether the rollback was performed.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The transaction was already committed (or is being committed) and <paramref name="throwIfAlreadyCommitted" /> is <c>true</c>.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     The consumer must be stopped but it isn't derived from <see cref="Consumer{TIdentifier}" />.
    /// </exception>
    Task<bool> RollbackAsync(
        Exception? exception,
        bool commitConsumer = false,
        bool throwIfAlreadyCommitted = true,
        bool stopConsuming = true);
}
