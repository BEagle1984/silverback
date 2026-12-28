// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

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
    public PartitionChannel(int capacity, TopicPartition topicPartition, ISilverbackLogger logger)
        : base(capacity, $"{topicPartition.Topic}[{topicPartition.Partition.Value}]", logger)
    {
        TopicPartition = topicPartition;
    }

    public TopicPartition TopicPartition { get; }

    /// <summary>
    ///     Gets a value indicating whether the channel is ending. Its restart then waits for the incarnation to be dead.
    /// </summary>
    public bool IsEnding => IsReadCanceled;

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
