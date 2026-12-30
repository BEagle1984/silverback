// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Storage;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.KafkaOffsetStore;

/// <summary>
///     The scope of the client side offset store. A scope is created per each consume cycle and is used to atomically store the processed
///     offsets.
/// </summary>
public sealed class KafkaOffsetStoreScope
{
    private readonly IKafkaOffsetStore _offsetStore;

    private readonly ConsumerPipelineContext _pipelineContext;

    private readonly string _groupId;

    // The last call of StoreOffsetsAsync, which the subscribers can call concurrently: the last one to set it wins
    private SubscriberStore? _lastSubscriberStore;

    /// <summary>
    ///     Initializes a new instance of the <see cref="KafkaOffsetStoreScope" /> class.
    /// </summary>
    /// <param name="offsetStore">
    ///     The <see cref="IKafkaOffsetStore" />.
    /// </param>
    /// <param name="context">
    ///     The <see cref="ISilverbackContext" />.
    /// </param>
    public KafkaOffsetStoreScope(IKafkaOffsetStore offsetStore, ConsumerPipelineContext context)
    {
        _pipelineContext = Check.NotNull(context);
        SilverbackContext = _pipelineContext.ServiceProvider.GetRequiredService<SilverbackContext>();
        _offsetStore = Check.NotNull(offsetStore);
        _groupId = (_pipelineContext.Consumer as KafkaConsumer)?.Configuration.GroupId ?? "";
    }

    /// <summary>
    ///     Gets the <see cref="ISilverbackContext" />.
    /// </summary>
    public ISilverbackContext SilverbackContext { get; }

    /// <summary>
    ///     Stores the offsets of the messages that have been processed in this scope.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Like with the consumer commit, the stored offset never passes a message that isn't processed yet: if a previous message of the
    ///         same partition is still being processed, the offset is left out and is stored together with the next one. Nothing is
    ///         stored for a custom sequence, or a chunked message being streamed, that is canceled before being completely received (e.g.
    ///         because the consumer is stopping), since it's consumed again.
    ///     </para>
    ///     <para>
    ///         The offsets are stored also while the partition is being revoked: the message was processed and the offsets are stored atomically
    ///         with the changes done by the subscriber, so that it isn't processed again after the partition is assigned again. They aren't
    ///         stored anymore once the consumer is notified that it lost the partition instead (e.g. after a session timeout), since another
    ///         consumer might be processing it already.
    ///     </para>
    ///     <para>
    ///         The offsets are stored in the enlisted storage transaction, if any. They are otherwise stored right away, and stay stored even
    ///         if the processing of the message fails afterward.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The method was called after the subscriber returned, and the messages were retried, the consumer was stopped, or the partition was
    ///     sought, revoked or lost.
    /// </exception>
    public async Task StoreOffsetsAsync()
    {
        // The messages are consumed again, or were stored by the consumer: storing them now could overwrite what's stored in the meantime
        if (_pipelineContext.Incarnation.Dead.IsCompleted)
        {
            throw new InvalidOperationException(
                "The offsets cannot be stored because the processing of the messages has ended. The method must be called, and awaited, " +
                "before the subscriber returns.");
        }

        if (_pipelineContext.IsInCanceledSequence())
            return;

        // Read before the offsets: the messages received in the meantime aren't covered
        IReadOnlyCollection<IBrokerMessageIdentifier> identifiers = _pipelineContext.GetCommitIdentifiers();
        IReadOnlyCollection<StorableOffset> offsets = GetOffsetsToStore(includeRevokedPartitions: true);

        SubscriberStore? previousStore = _lastSubscriberStore;
        IStorageTransaction? storageTransaction = SilverbackContext.GetStorageTransaction();
        SubscriberStore store = new(null, [], storageTransaction, storageTransaction == null ? GetAmbientTransaction() : null);

        // The same offsets are stored again only in another transaction, since the first one might have been rolled back to retry
        if (previousStore?.IsStored(offsets) == true && !store.IsInAnotherOpenTransaction(previousStore))
        {
            _lastSubscriberStore = previousStore with { CoveredIdentifiers = identifiers };
            return;
        }

        // Set also before storing, since a failed store might have taken place in the transaction
        _lastSubscriberStore = store;

        await StoreProcessedOffsetsAsync(offsets, SilverbackContext).ConfigureAwait(false);

        _lastSubscriberStore = store with
        {
            CoveredIdentifiers = identifiers,
            StoredOffsets = [.. offsets.Select(offset => offset.Offset)]
        };
    }

    /// <summary>
    ///     Stores the offsets of the messages about to be committed, unless the subscriber already did it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The offsets are stored in the storage transaction enlisted by the subscriber, if it's still open.
    ///     </para>
    ///     <para>
    ///         If the subscriber stored the offsets in a transaction that ended in the meantime, what's left (e.g. because it left the
    ///         sequence early) is stored with the next processed message: the transaction might have been rolled back, and there's no way to
    ///         tell.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    internal Task StoreCommittedOffsetsAsync()
    {
        SubscriberStore? subscriberStore = _lastSubscriberStore;

        if (subscriberStore?.CoveredIdentifiers != null &&
            subscriberStore.CoveredIdentifiers.SequenceEqual(_pipelineContext.GetCommitIdentifiers()))
        {
            return Task.CompletedTask;
        }

        IStorageTransaction? transaction = SilverbackContext.GetStorageTransaction();
        bool isEnded = transaction != null && !EnlistedDbTransaction.IsOpen(transaction);

        // Compared by reference, since the storage transactions that wrap the same object are equal, and Npgsql reuses the disposed ones
        if (subscriberStore is { IsTransactional: true } &&
            (transaction == null || isEnded || !ReferenceEquals(transaction, subscriberStore.StorageTransaction)))
        {
            return Task.CompletedTask;
        }

        if (_pipelineContext.IsInCanceledSequence())
            return Task.CompletedTask;

        IReadOnlyCollection<StorableOffset> offsets = GetOffsetsToStore(includeRevokedPartitions: true);
        ISilverbackContext? context = isEnded ? null : SilverbackContext;

        return subscriberStore?.IsStoredPermanently(offsets) == true
            ? Task.CompletedTask
            : StoreProcessedOffsetsAsync(offsets, context);
    }

    /// <summary>
    ///     Stores the offsets of the skipped messages outside the storage transaction enlisted by the subscribers, which failed with the
    ///     messages (see <see cref="Transaction.IConsumerTransactionManager.Skipping" />).
    /// </summary>
    /// <remarks>
    ///     The offsets are stored even if they were stored already in this scope, since they were stored in the failed transaction. The ones
    ///     of the partitions being revoked aren't stored, for the messages to be consumed again.
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    internal Task StoreSkippedOffsetsAsync() =>
        StoreProcessedOffsetsAsync(GetOffsetsToStore(includeRevokedPartitions: false), null);

    /// <summary>
    ///     Returns the offsets of the messages processed (or skipped) in this scope, formatted to be logged.
    /// </summary>
    /// <remarks>
    ///     They include the offsets that aren't stored because the consumer wouldn't commit them (see
    ///     <see cref="StoreSkippedOffsetsAsync" />), which can change in the meantime (e.g., when the partition is revoked).
    /// </remarks>
    /// <returns>
    ///     The offsets.
    /// </returns>
    internal string GetOffsetsToStoreLogString() =>
        string.Join(", ", _pipelineContext.GetCommitIdentifiers().Cast<KafkaOffset>().Select(offset => offset.ToVerboseLogString()));

    private static IReadOnlyCollection<KafkaOffsetUpdate> GetUpdates(IReadOnlyCollection<StorableOffset> offsets) =>
        [.. offsets.Select(offset => new KafkaOffsetUpdate(offset.Offset, offset.Replacement != null))];

    private static System.Transactions.Transaction? GetAmbientTransaction()
    {
        try
        {
            return System.Transactions.Transaction.Current;
        }
        catch (InvalidOperationException)
        {
            // The TransactionScope was completed but not disposed yet: only the stores that don't join it can still store the offsets
            return null;
        }
    }

    // The offsets of the partitions being revoked are stored only by the subscriber's storage transaction (and the commit), atomically with
    // the changes of the processed messages. They're read right before each store, since the assignment changes in the meantime.
    private IReadOnlyCollection<StorableOffset> GetOffsetsToStore(bool includeRevokedPartitions) =>
        _pipelineContext.Consumer is KafkaConsumer consumer
            ? consumer.GetStorableOffsets(_pipelineContext, includeRevokedPartitions)
            : [.. _pipelineContext.GetCommitIdentifiers().Cast<KafkaOffset>().Select(offset => new StorableOffset(offset, null))];

    private async Task StoreProcessedOffsetsAsync(IReadOnlyCollection<StorableOffset> offsets, ISilverbackContext? context)
    {
        if (offsets.Count == 0)
            return;

        bool isTransactional = context?.GetStorageTransaction() != null || GetAmbientTransaction() != null;

        await _offsetStore.StoreOffsetsAsync(_groupId, GetUpdates(offsets), context).ConfigureAwait(false);

        // The transaction can still be rolled back, restoring the greater offset. If the message fails after its offset was stored outside any
        // transaction, consuming it again sets another replacement.
        if (!isTransactional)
            offsets.ForEach(offset => offset.Replacement?.Complete());
    }

    // The covered identifiers are the ones of the messages whose offsets were stored, or left to the next message. They are null if the store
    // isn't completed (yet).
    private sealed record SubscriberStore(
        IReadOnlyCollection<IBrokerMessageIdentifier>? CoveredIdentifiers,
        IReadOnlyCollection<KafkaOffset> StoredOffsets,
        IStorageTransaction? StorageTransaction,
        System.Transactions.Transaction? AmbientTransaction)
    {
        public bool IsTransactional => StorageTransaction != null || AmbientTransaction != null;

        public bool IsStored(IReadOnlyCollection<StorableOffset> offsets) =>
            offsets.All(offset => StoredOffsets.Contains(offset.Offset));

        public bool IsStoredPermanently(IReadOnlyCollection<StorableOffset> offsets) => !IsTransactional && IsStored(offsets);

        // The storage transactions are compared by reference, since the ones that wrap the same object are equal, and Npgsql reuses the
        // object of a disposed transaction
        public bool IsInAnotherOpenTransaction(SubscriberStore previousStore) =>
            IsTransactional &&
            previousStore.IsTransactional &&
            (StorageTransaction != null
                ? EnlistedDbTransaction.IsOpen(StorageTransaction)
                : AmbientTransaction!.TransactionInformation.Status == System.Transactions.TransactionStatus.Active) &&
            (!ReferenceEquals(StorageTransaction, previousStore.StorageTransaction) ||
             !Equals(AmbientTransaction, previousStore.AmbientTransaction));
    }
}
