// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Collections.Generic;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The position of each partition: how far its records are resolved, and the offset that it was sought to via
///     <see cref="IKafkaConsumer.Seek" />, until a channel starts from it.
/// </summary>
/// <remarks>
///     Changed only while holding the assignment lock of the <see cref="KafkaConsumer" />, but it can also be read without it.
/// </remarks>
internal sealed class PartitionPositions
{
    private readonly ConcurrentDictionary<TopicPartition, ResolvedPrefixTracker> _trackers = new();

    // Until a channel starts from the sought offset, what's left of the previous one still resolves the records in its tracker
    private readonly ConcurrentDictionary<TopicPartition, Offset> _soughtOffsets = new();

    // The last prefix stored to be committed. A restart doesn't forget it, for a lower offset not to be stored while the records that follow
    // a failed one are consumed again.
    private readonly ConcurrentDictionary<TopicPartition, Offset> _storedPrefixes = new();

    // The offsets to be counted once the stored prefix includes them. Unlike the rest, accessed only while holding the assignment lock.
    private readonly Dictionary<TopicPartition, SortedSet<long>> _uncountedOffsets = [];

    // Set once the position went back, since the next offset to be stored client side can be lower than the stored one. Accessed only while
    // holding the assignment lock.
    private readonly Dictionary<TopicPartition, OffsetReplacement> _replacements = [];

    // The start offsets of the partitions assigned statically, until their first record. They aren't used as positions, since the client
    // resets the ones that don't exist (anymore): seeking to them again would skip the records produced in the meantime. Accessed only while
    // holding the assignment lock.
    private readonly Dictionary<TopicPartition, Offset> _staticStartOffsets = [];

    /// <summary>
    ///     Sets the position of a partition that is assigned.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the partition is consumed from, which can be a special one.
    /// </param>
    public void Assign(TopicPartitionOffset offset)
    {
        Remove(offset.TopicPartition);
        _trackers[offset.TopicPartition] = new ResolvedPrefixTracker(offset.Offset);
    }

    /// <summary>
    ///     Sets the offset that a partition is assigned with statically. Its position is set by the first record.
    /// </summary>
    /// <param name="offset">
    ///     The offset, which can be a special one.
    /// </param>
    public void AssignStatically(TopicPartitionOffset offset) => _staticStartOffsets[offset.TopicPartition] = offset.Offset;

    /// <summary>
    ///     Tracks a polled record.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void Track(TopicPartitionOffset offset)
    {
        GetOrAddTracker(offset.TopicPartition).Track(offset.Offset);

        if (_staticStartOffsets.Remove(offset.TopicPartition, out Offset startOffset) && offset.Offset < startOffset)
            _replacements[offset.TopicPartition] = new OffsetReplacement();
    }

    /// <summary>
    ///     Sets the position of a partition whose first record precedes the offset that it was assigned with.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void StartOver(TopicPartitionOffset offset)
    {
        Assign(offset);
        _replacements[offset.TopicPartition] = new OffsetReplacement();
    }

    /// <summary>
    ///     Sets the position of a partition whose discarded records are about to be consumed again.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the client was sought to.
    /// </param>
    public void Restart(TopicPartitionOffset offset)
    {
        _uncountedOffsets.Remove(offset.TopicPartition);
        _trackers[offset.TopicPartition] = new ResolvedPrefixTracker(offset.Offset, true);
        _replacements[offset.TopicPartition] = new OffsetReplacement();
    }

    /// <summary>
    ///     Sets the offset that the next channel must start from.
    /// </summary>
    /// <param name="offset">
    ///     The offset, which can be a special one.
    /// </param>
    public void Seek(TopicPartitionOffset offset) => _soughtOffsets[offset.TopicPartition] = offset.Offset;

    /// <summary>
    ///     Sets the position to the sought offset. The records before the previous position can be committed again.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition, which must have a sought offset.
    /// </param>
    public void StartFromSoughtOffset(TopicPartition topicPartition)
    {
        Offset offset = _soughtOffsets[topicPartition];
        Remove(topicPartition);
        _trackers[topicPartition] = new ResolvedPrefixTracker(offset, true);
        _replacements[topicPartition] = new OffsetReplacement();
    }

    /// <summary>
    ///     Sets the position to the end of the partition, once it's reached without knowing its actual offset.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    public void SetEnd(TopicPartition topicPartition)
    {
        if (_soughtOffsets.ContainsKey(topicPartition))
            _soughtOffsets[topicPartition] = Offset.End;
        else
            _trackers[topicPartition] = new ResolvedPrefixTracker(Offset.End);
    }

    /// <summary>
    ///     Gets the offset that the next channel must start from.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset, which can be a special one, or <c>null</c> if the partition wasn't sought or a channel started from it already.
    /// </returns>
    public Offset? GetSoughtOffset(TopicPartition topicPartition) =>
        _soughtOffsets.TryGetValue(topicPartition, out Offset offset) ? offset : null;

    public void ForgetSoughtOffset(TopicPartition topicPartition) => _soughtOffsets.TryRemove(topicPartition, out _);

    /// <summary>
    ///     Gets the first offset that isn't resolved yet, or the sought one.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset, or <c>null</c> if it isn't known because no record was polled yet. It's <see cref="Offset.End" /> if the end of the
    ///     partition was sought, or reached before any record.
    /// </returns>
    public Offset? GetPosition(TopicPartition topicPartition)
    {
        Offset? position = GetSoughtOffset(topicPartition) ?? GetTracker(topicPartition)?.Prefix;

        // The offsets relative to the end aren't flagged as special
        return position?.Value >= 0 || position == Offset.End ? position : null;
    }

    public ResolvedPrefixTracker? GetTracker(TopicPartition topicPartition) =>
        _trackers.TryGetValue(topicPartition, out ResolvedPrefixTracker? tracker) ? tracker : null;

    /// <summary>
    ///     Gets the tracker of the records of the specified partition. It's created by the first record if the partition is assigned statically.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The tracker.
    /// </returns>
    public ResolvedPrefixTracker GetOrAddTracker(TopicPartition topicPartition) =>
        _trackers.GetOrAdd(topicPartition, static _ => new ResolvedPrefixTracker(Offset.Unset));

    /// <summary>
    ///     Checks whether the prefix commits any record that isn't committed yet.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <param name="prefix">
    ///     The prefix.
    /// </param>
    /// <param name="startOffset">
    ///     The offset that the prefix started from.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the prefix must be stored, otherwise <c>false</c>.
    /// </returns>
    public bool MustStorePrefix(TopicPartition topicPartition, Offset prefix, Offset startOffset) =>
        prefix > startOffset && (!_storedPrefixes.TryGetValue(topicPartition, out Offset storedPrefix) || prefix > storedPrefix);

    public bool IsStored(KafkaOffset offset) =>
        _storedPrefixes.TryGetValue(offset.TopicPartition, out Offset storedPrefix) && offset.Offset < storedPrefix;

    public void SetStoredPrefix(TopicPartition topicPartition, Offset prefix) => _storedPrefixes[topicPartition] = prefix;

    /// <summary>
    ///     Gets the pending replacement of the stored offset.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The replacement, or <c>null</c> if the position didn't go back, or an offset was stored since then.
    /// </returns>
    public OffsetReplacement? GetReplacement(TopicPartition topicPartition) =>
        _replacements.TryGetValue(topicPartition, out OffsetReplacement? replacement) && !replacement.IsCompleted ? replacement : null;

    /// <summary>
    ///     Adds a completed message, or the last one of a completed sequence, to be counted by <see cref="TakeStoredCount" />.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the message.
    /// </param>
    public void AddCompleted(KafkaOffset offset)
    {
        if (!_uncountedOffsets.TryGetValue(offset.TopicPartition, out SortedSet<long>? offsets))
            _uncountedOffsets[offset.TopicPartition] = offsets = [];

        offsets.Add(offset.Offset);
    }

    /// <summary>
    ///     Counts the completed messages and sequences that the stored prefix includes, except the ones that were counted already.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The number of messages and sequences.
    /// </returns>
    public int TakeStoredCount(TopicPartition topicPartition)
    {
        if (!_uncountedOffsets.TryGetValue(topicPartition, out SortedSet<long>? offsets))
            return 0;

        int count = 0;

        while (offsets.Count > 0 && IsStored(new KafkaOffset(topicPartition, offsets.Min)))
        {
            offsets.Remove(offsets.Min);
            count++;
        }

        return count;
    }

    /// <summary>
    ///     Forgets the position of a partition that isn't assigned anymore.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    public void Remove(TopicPartition topicPartition)
    {
        _trackers.TryRemove(topicPartition, out _);
        _soughtOffsets.TryRemove(topicPartition, out _);
        _storedPrefixes.TryRemove(topicPartition, out _);
        _uncountedOffsets.Remove(topicPartition);
        _replacements.Remove(topicPartition);
        _staticStartOffsets.Remove(topicPartition);
    }

    /// <summary>
    ///     Forgets every position. Used when a new native consumer is connected, since nothing polled before can be consumed again from it.
    /// </summary>
    public void Clear()
    {
        _trackers.Clear();
        _soughtOffsets.Clear();
        _storedPrefixes.Clear();
        _uncountedOffsets.Clear();
        _replacements.Clear();
        _staticStartOffsets.Clear();
    }
}
