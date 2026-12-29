// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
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

    private readonly Dictionary<TopicPartition, Offset> _lastStoredOffsets = [];

    // The messages covered by the last call, even if there was nothing to be stored
    private IReadOnlyCollection<IBrokerMessageIdentifier>? _handledIdentifiers;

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
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    public async Task StoreOffsetsAsync()
    {
        if (_pipelineContext.IsInCanceledSequence())
            return;

        // Read before the offsets: the messages received in the meantime aren't covered
        IReadOnlyCollection<IBrokerMessageIdentifier> identifiers = _pipelineContext.GetCommitIdentifiers();
        IReadOnlyCollection<KafkaOffset> offsets = GetOffsetsToStore(includeRevokedPartitions: true);

        if (offsets.Count > 0 && !AreAllStoredAlready(offsets))
        {
            await _offsetStore.StoreOffsetsAsync(_groupId, offsets, SilverbackContext).ConfigureAwait(false);

            foreach (KafkaOffset offset in offsets)
            {
                _lastStoredOffsets[offset.TopicPartition] = offset.Offset;
            }
        }

        _handledIdentifiers = identifiers;
    }

    /// <summary>
    ///     Stores the offsets of the messages about to be committed, unless the subscriber already did it.
    /// </summary>
    /// <remarks>
    ///     The offset to be stored might be higher in the meantime, but the storage transaction enlisted by the subscriber is completed.
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    internal Task StoreCommittedOffsetsAsync() =>
        _handledIdentifiers != null && _handledIdentifiers.SequenceEqual(_pipelineContext.GetCommitIdentifiers())
            ? Task.CompletedTask
            : StoreOffsetsAsync();

    /// <summary>
    ///     Stores the offsets of the skipped messages outside the storage transaction enlisted by the subscribers, which failed with the
    ///     messages (see <see cref="Transaction.IConsumerTransactionManager.Skipping" />).
    /// </summary>
    /// <remarks>
    ///     The offsets are stored even if they were stored already in this scope, since they were stored in the failed transaction. The ones
    ///     of the partitions being revoked aren't stored, for the messages to be consumed again. Since the offsets are stored outside any
    ///     transaction, the store can complete after a concurrent store of a higher offset (e.g., when an incomplete chunked message is
    ///     aborted by its timeout while the next messages are committed), leaving the stored offset lower than the committed one until the
    ///     next message is committed, so that some messages may be consumed again after a restart or rebalance.
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    internal Task StoreSkippedOffsetsAsync()
    {
        IReadOnlyCollection<KafkaOffset> offsets = GetOffsetsToStore(includeRevokedPartitions: false);

        return offsets.Count == 0 ? Task.CompletedTask : _offsetStore.StoreOffsetsAsync(_groupId, offsets, context: null);
    }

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

    // The offsets of the partitions being revoked are stored only by the subscriber's storage transaction (and the commit), atomically with
    // the changes of the processed messages. They're read right before each store, since the assignment changes in the meantime.
    private IReadOnlyCollection<KafkaOffset> GetOffsetsToStore(bool includeRevokedPartitions) =>
        _pipelineContext.Consumer is KafkaConsumer consumer
            ? consumer.GetStorableOffsets(_pipelineContext, includeRevokedPartitions)
            : [.. _pipelineContext.GetCommitIdentifiers().Cast<KafkaOffset>()];

    private bool AreAllStoredAlready(IReadOnlyCollection<KafkaOffset> offsets) =>
        offsets.All(offset => _lastStoredOffsets.TryGetValue(offset.TopicPartition, out Offset storedOffset) &&
                              offset.Offset == storedOffset);
}
