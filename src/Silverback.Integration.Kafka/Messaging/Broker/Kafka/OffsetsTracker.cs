// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Collections.Generic;
using Confluent.Kafka;
using Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Keeps track of the offsets of the messages being consumed.
/// </summary>
public sealed class OffsetsTracker : IBrokerMessageIdentifiersTracker
{
    private readonly ConcurrentDictionary<TopicPartition, KafkaOffset> _commitOffsets = new();

    private readonly ConcurrentDictionary<TopicPartition, KafkaOffset> _rollbackOffsets = new();

    /// <summary>
    ///     Tracks the specified offset.
    /// </summary>
    /// <param name="offset">
    ///     The offset to be tracked.
    /// </param>
    public void TrackOffset(KafkaOffset offset)
    {
        Check.NotNull(offset);

        _commitOffsets.AddOrUpdate(
            offset.TopicPartition,
            static (_, newOffset) => newOffset,
            static (_, existingOffset, newOffset) => newOffset > existingOffset ? newOffset : existingOffset,
            offset.GetCommitOffset());

        _rollbackOffsets.AddOrUpdate(
            offset.TopicPartition,
            static (_, newOffset) => newOffset,
            static (_, existingOffset, newOffset) => newOffset < existingOffset || existingOffset.IsSpecial ? newOffset : existingOffset,
            offset);
    }

    /// <summary>
    ///     Tracks the specified offset.
    /// </summary>
    /// <param name="offset">
    ///     The offset to be tracked.
    /// </param>
    public void TrackOffset(TopicPartitionOffset offset) => TrackOffset(new KafkaOffset(offset));

    /// <summary>
    ///     Removes the tracked offset for the specified partition.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition to be untracked.
    /// </param>
    public void UntrackPartition(TopicPartition topicPartition)
    {
        _rollbackOffsets.TryRemove(topicPartition, out _);
        _commitOffsets.TryRemove(topicPartition, out _);
    }

    /// <summary>
    ///     Marks the specified offset as committed.
    /// </summary>
    /// <param name="offset">
    ///     The offset to be marked as committed.
    /// </param>
    public void Commit(KafkaOffset offset)
    {
        Check.NotNull(offset);

        _rollbackOffsets.AddOrUpdate(
            offset.TopicPartition,
            static (_, newOffset) => newOffset,
            static (_, existingOffset, newOffset) => newOffset > existingOffset ? newOffset : existingOffset,
            offset.GetNextOffset()); // Commit next offset (+1)
    }

    /// <summary>
    ///     Gets the offsets to be used to commit after successful processing.
    /// </summary>
    /// <returns>
    ///     The offsets to be used to commit.
    /// </returns>
    public IReadOnlyCollection<KafkaOffset> GetCommitOffsets() => _commitOffsets.Values.AsReadOnlyCollection();

    /// <summary>
    ///     Gets the offsets to be used to rollback in case of error.
    /// </summary>
    /// <returns>
    ///     The offsets to be used to rollback.
    /// </returns>
    public IReadOnlyCollection<KafkaOffset> GetRollbackOffSets() => _rollbackOffsets.Values.AsReadOnlyCollection();

    /// <inheritdoc cref="IBrokerMessageIdentifiersTracker.TrackIdentifier" />
    void IBrokerMessageIdentifiersTracker.TrackIdentifier(IBrokerMessageIdentifier identifier) => TrackOffset((KafkaOffset)identifier);

    /// <inheritdoc cref="IBrokerMessageIdentifiersTracker.GetCommitIdentifiers" />
    IReadOnlyCollection<IBrokerMessageIdentifier> IBrokerMessageIdentifiersTracker.GetCommitIdentifiers() => GetCommitOffsets();

    /// <inheritdoc cref="IBrokerMessageIdentifiersTracker.GetRollbackIdentifiers" />
    IReadOnlyCollection<IBrokerMessageIdentifier> IBrokerMessageIdentifiersTracker.GetRollbackIdentifiers() => GetRollbackOffSets();

    /// <summary>
    ///     Tracks the offset assigned to a partition, replacing the offsets tracked for it. No record is polled yet: only the rollback
    ///     offset is known.
    /// </summary>
    /// <param name="offset">
    ///     The assigned offset. The ones that the client has to look up (e.g. <see cref="Offset.Beginning" /> or the ones relative to the end
    ///     of the partition) are tracked as <see cref="Offset.Unset" />, except for <see cref="Offset.End" />.
    /// </param>
    internal void TrackAssignedOffset(TopicPartitionOffset offset)
    {
        _commitOffsets[offset.TopicPartition] = new KafkaOffset(offset.TopicPartition, Offset.Unset);
        _rollbackOffsets[offset.TopicPartition] = offset.Offset.Value >= 0 || offset.Offset == Offset.End
            ? new KafkaOffset(offset)
            : new KafkaOffset(offset.TopicPartition, Offset.Unset);
    }

    /// <summary>
    ///     Gets the offset to roll the specified partition back to in case of error, i.e. its first uncommitted offset.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset, or <c>null</c> if the partition isn't tracked.
    /// </returns>
    internal KafkaOffset? GetRollbackOffset(TopicPartition topicPartition) => _rollbackOffsets.GetValueOrDefault(topicPartition);

    /// <summary>
    ///     Returns a value indicating whether a record of the specified partition was polled since it was assigned or sought.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     <c>true</c> if a record was polled, otherwise <c>false</c>.
    /// </returns>
    internal bool IsPolled(TopicPartition topicPartition) => _commitOffsets.GetValueOrDefault(topicPartition) is { IsSpecial: false };

    /// <summary>
    ///     Gets the offset assigned to the specified partition, if none of its records was polled yet.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset, or <c>null</c> if a record was polled, if the partition isn't tracked or if a special offset was assigned.
    /// </returns>
    internal KafkaOffset? GetNotPolledOffset(TopicPartition topicPartition) =>
        _rollbackOffsets.GetValueOrDefault(topicPartition) is { IsSpecial: false } rollbackOffset &&
        _commitOffsets.GetValueOrDefault(topicPartition) is { IsSpecial: true }
            ? rollbackOffset
            : null;

    /// <summary>
    ///     Gets the first uncommitted offset of the specified partition, if any of its records was polled but not committed yet, i.e. the
    ///     offset to seek to in order to consume the discarded records again.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset to seek to, or <c>null</c> if there is no record to be consumed again.
    /// </returns>
    internal KafkaOffset? GetReplayOffset(TopicPartition topicPartition) =>
        _rollbackOffsets.GetValueOrDefault(topicPartition) is { IsSpecial: false } rollbackOffset &&
        _commitOffsets.GetValueOrDefault(topicPartition) is { IsSpecial: false } lastOffset &&
        rollbackOffset <= lastOffset
            ? rollbackOffset
            : null;

    /// <summary>
    ///     Removes all tracked offsets.
    /// </summary>
    /// <remarks>
    ///     Used when a new native consumer is connected, since nothing tracked before can be consumed again from it.
    /// </remarks>
    internal void Clear()
    {
        _rollbackOffsets.Clear();
        _commitOffsets.Clear();
    }
}
