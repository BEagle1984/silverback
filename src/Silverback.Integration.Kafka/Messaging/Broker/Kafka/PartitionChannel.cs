// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Confluent.Kafka;
using Silverback.Diagnostics;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The channel of a partition, or of all the partitions processed together. It has a single incarnation: a restart replaces the channel,
///     once its incarnation is dead.
/// </summary>
/// <remarks>
///     The state of the restart is guarded by the assignment lock of the <see cref="KafkaConsumer" />.
/// </remarks>
internal sealed class PartitionChannel : ConsumerChannel<ConsumeResult<byte[]?, byte[]?>>
{
    private readonly ConcurrentDictionary<TopicPartition, ResolvedPrefixTracker> _resolvedPrefixTrackers = new();

    public PartitionChannel(int capacity, TopicPartition topicPartition, ISilverbackLogger logger)
        : base(capacity, $"{topicPartition.Topic}[{topicPartition.Partition.Value}]", logger)
    {
        TopicPartition = topicPartition;
    }

    public TopicPartition TopicPartition { get; }

    /// <summary>
    ///     Gets the identifier that distinguishes the channel from the ones that replace it.
    /// </summary>
    public Guid InstanceId { get; } = Guid.NewGuid();

    /// <summary>
    ///     Gets the partitions that the consumer lost, instead of having them revoked, since the channel was started. Their messages read by
    ///     the channel must be neither committed nor rolled back anymore, not even if the partitions are assigned again.
    /// </summary>
    public HashSet<TopicPartition> LostPartitions { get; } = [];

    /// <summary>
    ///     Gets a value indicating whether the channel was ended by a stop and nothing is being processed anymore. Its restart can still be
    ///     loading the stored offsets, which aren't needed after a stop.
    /// </summary>
    public bool IsStoppedAndDead => IsStopRequested && Incarnation!.Dead.IsCompleted;

    /// <summary>
    ///     Gets the lowest offset rolled back in each partition, or <c>null</c> if the channel wasn't ended by a rollback.
    /// </summary>
    public Dictionary<TopicPartition, Offset>? RolledBackOffsets { get; private set; }

    /// <summary>
    ///     Gets the ends of partition handed over to the channel that weren't read yet.
    /// </summary>
    public ConcurrentDictionary<TopicPartition, ConsumeResult<byte[]?, byte[]?>> UnreadEnds { get; } = new();

    /// <summary>
    ///     Tracks a record that is about to be written to the channel, until it's resolved.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void TrackRecord(TopicPartitionOffset offset) =>
        _resolvedPrefixTrackers.GetOrAdd(offset.TopicPartition, static _ => new ResolvedPrefixTracker()).Track(offset.Offset);

    /// <summary>
    ///     Marks the records as resolved.
    /// </summary>
    /// <param name="messages">
    ///     The messages read by the channel.
    /// </param>
    public void ResolveRecords(IReadOnlyCollection<BrokerMessage> messages)
    {
        foreach (BrokerMessage message in messages)
        {
            KafkaOffset offset = (KafkaOffset)message.Identifier;
            _resolvedPrefixTrackers.GetValueOrDefault(offset.TopicPartition)?.Resolve(offset.Offset);
        }
    }

    /// <summary>
    ///     Checks whether the offset to be stored would commit a record that isn't resolved.
    /// </summary>
    /// <param name="offset">
    ///     The offset to be stored.
    /// </param>
    /// <returns>
    ///     The resolved prefix that the offset is past, or <c>null</c> (see <see cref="ResolvedPrefixTracker.CheckStoredOffset" />).
    /// </returns>
    public long? CheckStoredOffset(TopicPartitionOffset offset) =>
        _resolvedPrefixTrackers.GetValueOrDefault(offset.TopicPartition)?.CheckStoredOffset(offset.Offset);

    /// <summary>
    ///     Tracks a rolled back offset.
    /// </summary>
    /// <param name="offset">
    ///     The offset.
    /// </param>
    public void TrackRollback(KafkaOffset offset)
    {
        RolledBackOffsets ??= [];

        // The special offsets (e.g. unset) compare lower than any actual offset
        if (!offset.IsSpecial &&
            (!RolledBackOffsets.TryGetValue(offset.TopicPartition, out Offset lowestOffset) || offset.Offset < lowestOffset))
        {
            RolledBackOffsets[offset.TopicPartition] = offset.Offset;
        }
    }
}
