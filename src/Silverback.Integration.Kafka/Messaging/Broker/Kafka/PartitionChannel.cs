// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Confluent.Kafka;
using Silverback.Diagnostics;
using Silverback.Util;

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
    private readonly ConcurrentDictionary<TopicPartition, ResolvedPrefixTracker> _trackers = new();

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
    ///     Gets or sets a value indicating whether a message read by the channel was rolled back.
    /// </summary>
    public bool IsRolledBack { get; set; }

    /// <summary>
    ///     Gets the ends of partition handed over to the channel that weren't read yet.
    /// </summary>
    public ConcurrentDictionary<TopicPartition, ConsumeResult<byte[]?, byte[]?>> UnreadEnds { get; } = new();

    /// <summary>
    ///     Gets the partitions that any record written to the channel belongs to.
    /// </summary>
    public IEnumerable<TopicPartition> TrackedPartitions => _trackers.Keys;

    /// <summary>
    ///     Gets the tracker of the records of the specified partition that were written to the channel.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The tracker, or <c>null</c> if no record was written.
    /// </returns>
    public ResolvedPrefixTracker? GetTracker(TopicPartition topicPartition) => _trackers.GetValueOrDefault(topicPartition);

    /// <summary>
    ///     Sets the tracker of the records of a partition, before the first one is written to the channel. The channel keeps using it after the
    ///     position of the partition is moved, for what's left of its processing not to resolve the records of the next channel.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <param name="tracker">
    ///     The tracker.
    /// </param>
    public void SetTracker(TopicPartition topicPartition, ResolvedPrefixTracker tracker) => _trackers[topicPartition] = tracker;

    /// <summary>
    ///     Marks the records as resolved.
    /// </summary>
    /// <param name="messages">
    ///     The messages read by the channel.
    /// </param>
    public void ResolveRecords(IReadOnlyCollection<BrokerMessage> messages) =>
        messages.ForEach(message => ResolveRecord((KafkaOffset)message.Identifier));

    /// <summary>
    ///     Marks the record as resolved.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record read by the channel.
    /// </param>
    public void ResolveRecord(KafkaOffset offset) => GetTracker(offset.TopicPartition)?.Resolve(offset.Offset);
}
