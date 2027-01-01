// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The position of a partition: how far its records are resolved, and the offset that it was sought to via
///     <see cref="IKafkaConsumer.Seek" />, until a channel starts from it.
/// </summary>
/// <remarks>
///     It's never cleared, but replaced as a whole by the next assignment, by the end of a revocation, by the start from a sought offset, or
///     by a first record that precedes it. A lost partition keeps it.
/// </remarks>
internal sealed class PartitionPosition
{
    // Counted once the stored prefix includes them
    private readonly SortedSet<long> _uncountedOffsets = [];

    // The last prefix stored to be committed. A restart doesn't forget it, for a lower offset not to be stored while the records that follow
    // a failed one are consumed again.
    private Offset? _storedPrefix;

    // Kept until the first record. It isn't used as position, since the client resets the ones that don't exist (anymore): seeking to it
    // again would skip the records produced in the meantime.
    private Offset? _staticStartOffset;

    private PartitionPosition()
    {
    }

    /// <summary>
    ///     Gets the tracker of the polled records. It's <c>null</c> until the first one if the partition is assigned statically.
    /// </summary>
    public ResolvedPrefixTracker? Tracker { get; private set; }

    /// <summary>
    ///     Gets the offset that the next channel must start from, which can be a special one, or <c>null</c> if the partition wasn't sought or
    ///     a channel started from it already. Until then, what's left of the previous channel still resolves the records in the
    ///     <see cref="Tracker" />.
    /// </summary>
    public Offset? SoughtOffset { get; private set; }

    /// <summary>
    ///     Gets a value indicating whether no record was polled since the partition was assigned or sought to an offset that the client looks
    ///     up in the background, and the lookup might not be completed yet. Also if the end was sought, or reached before any record.
    /// </summary>
    public bool IsUnknown => (SoughtOffset ?? Tracker?.Prefix) is not { Value: >= 0 };

    /// <summary>
    ///     Gets the pending replacement of the stored offset, or <c>null</c> if the position didn't go back, or an offset was stored since. The
    ///     next offset to be stored client side can be lower than the stored one.
    /// </summary>
    public OffsetReplacement? Replacement
    {
        get => field is { IsCompleted: false } ? field : null;
        private set;
    }

    /// <summary>
    ///     Creates the position of a partition that isn't assigned.
    /// </summary>
    /// <returns>
    ///     The position.
    /// </returns>
    public static PartitionPosition None() => new();

    /// <summary>
    ///     Creates the position of a partition that is assigned.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the partition is consumed from, which can be a special one.
    /// </param>
    /// <returns>
    ///     The position.
    /// </returns>
    public static PartitionPosition Assigned(Offset offset) => new() { Tracker = new ResolvedPrefixTracker(offset) };

    /// <summary>
    ///     Creates the position of a partition that is assigned statically, which is set by the first record.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the partition is assigned with, which can be a special one.
    /// </param>
    /// <returns>
    ///     The position.
    /// </returns>
    public static PartitionPosition AssignedStatically(Offset offset) => new() { _staticStartOffset = offset };

    /// <summary>
    ///     Creates the position of a partition that was moved. The records before the previous position can be committed again.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the client was sought or went back to, which can be a special one.
    /// </param>
    /// <returns>
    ///     The position.
    /// </returns>
    public static PartitionPosition Moved(Offset offset) => new()
    {
        Tracker = new ResolvedPrefixTracker(offset, true),
        Replacement = new OffsetReplacement()
    };

    public ResolvedPrefixTracker GetOrAddTracker() => Tracker ??= new ResolvedPrefixTracker(Offset.Unset);

    /// <summary>
    ///     Tracks a polled record.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void Track(Offset offset)
    {
        GetOrAddTracker().Track(offset);

        if (offset < _staticStartOffset)
            Replacement = new OffsetReplacement();

        _staticStartOffset = null;
    }

    /// <summary>
    ///     Tracks that the end of the partition was polled. It becomes the position if that isn't known, but not with its actual offset, since
    ///     the end might precede the lookup.
    /// </summary>
    public void TrackEnd()
    {
        if (!IsUnknown)
            Tracker!.TrackEnd();
        else if (SoughtOffset != null)
            SoughtOffset = Offset.End;
        else
            Tracker = new ResolvedPrefixTracker(Offset.End);
    }

    /// <summary>
    ///     Goes back to the offset that the client was sought to, for the discarded records to be consumed again.
    /// </summary>
    /// <param name="offset">
    ///     The offset.
    /// </param>
    public void Restart(Offset offset)
    {
        _uncountedOffsets.Clear();
        Tracker = new ResolvedPrefixTracker(offset, true);
        Replacement = new OffsetReplacement();
    }

    /// <summary>
    ///     Sets the offset that the next channel must start from.
    /// </summary>
    /// <param name="offset">
    ///     The offset, which can be a special one.
    /// </param>
    public void Seek(Offset offset) => SoughtOffset = offset;

    public void ForgetSoughtOffset() => SoughtOffset = null;

    /// <summary>
    ///     Checks whether the prefix commits any record that isn't committed yet.
    /// </summary>
    /// <param name="prefix">
    ///     The prefix.
    /// </param>
    /// <param name="startOffset">
    ///     The offset that the prefix started from.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the prefix must be stored, otherwise <c>false</c>.
    /// </returns>
    public bool MustStorePrefix(Offset prefix, Offset startOffset) =>
        prefix > startOffset && (_storedPrefix is not { } storedPrefix || prefix > storedPrefix);

    public bool IsStored(Offset offset) => offset < _storedPrefix;

    public void SetStoredPrefix(Offset prefix) => _storedPrefix = prefix;

    /// <summary>
    ///     Adds a completed message, or the last one of a completed sequence, to be counted by <see cref="TakeStoredCount" />.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the message.
    /// </param>
    public void AddCompleted(Offset offset) => _uncountedOffsets.Add(offset);

    /// <summary>
    ///     Counts the completed messages and sequences that the stored prefix includes, except the ones that were counted already.
    /// </summary>
    /// <returns>
    ///     The number of messages and sequences.
    /// </returns>
    public int TakeStoredCount()
    {
        int count = 0;

        while (_uncountedOffsets.Count > 0 && IsStored(_uncountedOffsets.Min))
        {
            _uncountedOffsets.Remove(_uncountedOffsets.Min);
            count++;
        }

        return count;
    }
}
