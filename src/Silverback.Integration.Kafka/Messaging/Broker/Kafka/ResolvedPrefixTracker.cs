// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Tracks the records polled from a partition since it was assigned, sought or restarted, until they are resolved. All the records
///     before the resolved <see cref="Prefix" /> are processed or skipped: it's the only offset that can be committed.
/// </summary>
/// <remarks>
///     It's never reset: the next assignment, seek or restart replaces it, so that an outdated outcome can't move the new position.
/// </remarks>
internal sealed class ResolvedPrefixTracker
{
    // Nothing is called while holding it
    private readonly System.Threading.Lock _lock = new();

    private readonly SortedSet<long> _unresolvedOffsets = [];

    private readonly bool _isSought;

    private long _startOffset;

    private long? _firstOffset;

    private long? _lastOffset;

    private long? _rolledBackOffset;

    private bool _isEndPolled;

    // Without the ones left out, unlike the _rolledBackOffset
    private long? _consumedAgainOffset;

    // Null until the channel begins to end
    private HashSet<long>? _leftOutOffsets;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ResolvedPrefixTracker" /> class.
    /// </summary>
    /// <param name="startOffset">
    ///     The offset that the partition is consumed from. The ones that the client has to look up (e.g. <see cref="Offset.Beginning" /> or
    ///     the ones relative to the end of the partition) are treated as <see cref="Offset.Unset" />, except for <see cref="Offset.End" />.
    /// </param>
    /// <param name="isSought">
    ///     Whether the client was sought to the offset, instead of having it assigned.
    /// </param>
    public ResolvedPrefixTracker(Offset startOffset, bool isSought = false)
    {
        _isSought = isSought;
        _startOffset = startOffset.Value >= 0 || startOffset == Offset.End ? startOffset : Offset.Unset;
    }

    /// <summary>
    ///     Gets the offset that the partition is consumed from, which is the one of the first record if it had to be looked up.
    /// </summary>
    public Offset StartOffset
    {
        get
        {
            lock (_lock)
            {
                return _startOffset;
            }
        }
    }

    /// <summary>
    ///     Gets a value indicating whether any record was polled.
    /// </summary>
    public bool IsPolled
    {
        get
        {
            lock (_lock)
            {
                return _lastOffset != null;
            }
        }
    }

    /// <summary>
    ///     Gets the lowest offset that the next record can have, or <c>null</c> if it isn't known.
    /// </summary>
    public Offset? ExpectedOffset
    {
        get
        {
            lock (_lock)
            {
                long expectedOffset = (_lastOffset + 1) ?? _startOffset;

                return expectedOffset >= 0 ? expectedOffset : null;
            }
        }
    }

    /// <summary>
    ///     Gets the first offset that is either unresolved or rolled back, or the one after the last record if there is none. It's the
    ///     <see cref="StartOffset" />, which can be a special one, until the first record is resolved.
    /// </summary>
    public Offset Prefix
    {
        get
        {
            lock (_lock)
            {
                return GetPrefixCore();
            }
        }
    }

    /// <summary>
    ///     Gets the offset to seek to for the discarded records to be consumed again, or <c>null</c> if there are none. If no record was
    ///     polled since the client was sought, it's the same offset again, since pausing the partition can undo the seek (see
    ///     <see cref="PartitionPauses" />). An assigned offset isn't returned: the client might not know the partition yet.
    /// </summary>
    public Offset? RestartOffset
    {
        get
        {
            lock (_lock)
            {
                long prefix = GetPrefixCore();
                bool mustSeek = _lastOffset == null ? _isSought && prefix >= 0 : prefix <= _lastOffset;

                return mustSeek ? prefix : null;
            }
        }
    }

    /// <summary>
    ///     Tracks a record as unresolved, before anything can process it.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void Track(Offset offset)
    {
        lock (_lock)
        {
            if (_startOffset < 0)
                _startOffset = offset;

            _unresolvedOffsets.Add(offset);
            _firstOffset ??= offset;
            _lastOffset = offset;
        }
    }

    /// <summary>
    ///     Tracks that the end of the partition was polled, and therefore all the records before it. The offset of the last record doesn't
    ///     tell it, because the ones right before the end can belong to control records, or to records that were deleted.
    /// </summary>
    public void TrackEnd()
    {
        lock (_lock)
        {
            _isEndPolled = true;
        }
    }

    /// <summary>
    ///     Marks a record as resolved. An unknown offset is ignored.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void Resolve(Offset offset)
    {
        lock (_lock)
        {
            _unresolvedOffsets.Remove(offset);
        }
    }

    /// <summary>
    ///     Prevents the prefix from passing a record that is consumed again, even if it's resolved.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record. A special offset is ignored.
    /// </param>
    public void TrackRollback(Offset offset)
    {
        lock (_lock)
        {
            if (offset.IsSpecial)
                return;

            _rolledBackOffset = Math.Min(offset, _rolledBackOffset ?? offset);

            // Once the channel is ending, a resolved record is rolled back only because it's part of a sequence, whose other records tell
            // whether it has to be consumed again (e.g. the first one was filtered out, and the others are left out)
            bool isLeftOut = _leftOutOffsets != null && (_leftOutOffsets.Contains(offset) || !_unresolvedOffsets.Contains(offset));

            if (!isLeftOut)
                _consumedAgainOffset = Math.Min(offset, _consumedAgainOffset ?? offset);
        }
    }

    /// <summary>
    ///     Gets the <see cref="Prefix" /> as it would be if the specified records were resolved.
    /// </summary>
    /// <param name="offsets">
    ///     The offsets of the records.
    /// </param>
    /// <returns>
    ///     The prefix.
    /// </returns>
    public Offset GetPrefixIfResolved(HashSet<long> offsets)
    {
        lock (_lock)
        {
            return GetPrefixCore(offsets);
        }
    }

    /// <summary>
    ///     Leaves out the records that were waiting for other ones when their channel began to end: they don't have to be consumed again for
    ///     the partition to be caught up, and neither do the ones that are resolved already. Must be called before they are rolled back with
    ///     the channel, also if none is waiting. They still hold the <see cref="Prefix" /> back.
    /// </summary>
    /// <param name="offsets">
    ///     The offsets of the records.
    /// </param>
    public void LeaveOut(IEnumerable<long> offsets)
    {
        lock (_lock)
        {
            _leftOutOffsets = [.. offsets];
        }
    }

    /// <summary>
    ///     Checks whether the record was left out (see <see cref="LeaveOut" />).
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the record was left out, otherwise <c>false</c>.
    /// </returns>
    public bool IsLeftOut(Offset offset)
    {
        lock (_lock)
        {
            return _leftOutOffsets?.Contains(offset) == true;
        }
    }

    /// <summary>
    ///     Gets the unresolved records before the end of the partition.
    /// </summary>
    /// <param name="endOffset">
    ///     The offset after the last record.
    /// </param>
    /// <returns>
    ///     The offsets of the records, or <c>null</c> if the records before the end weren't all polled yet, or have to be consumed again.
    /// </returns>
    public IReadOnlyCollection<long>? GetUnresolvedUntil(Offset endOffset)
    {
        lock (_lock)
        {
            if (!IsReadUntilCore(endOffset) || _consumedAgainOffset < endOffset)
                return null;

            return [.. _unresolvedOffsets.Where(offset => offset < endOffset)];
        }
    }

    private bool IsReadUntilCore(Offset endOffset)
    {
        long nextOffset = (_lastOffset + 1) ?? _startOffset;

        return _isEndPolled || nextOffset == Offset.End || nextOffset >= endOffset;
    }

    private long GetPrefixCore(HashSet<long>? resolvedOffsets = null)
    {
        long prefix = GetFirstUnresolvedOffsetCore(resolvedOffsets) ?? (_lastOffset + 1) ?? _startOffset;

        // The first record tracked might not be the first one to be consumed: a stopping consumer drops the ones polled before it
        if (prefix == _firstOffset)
            prefix = _startOffset;

        return _rolledBackOffset < prefix ? _rolledBackOffset.Value : prefix;
    }

    private long? GetFirstUnresolvedOffsetCore(HashSet<long>? resolvedOffsets)
    {
        foreach (long offset in _unresolvedOffsets)
        {
            if (resolvedOffsets?.Contains(offset) != true)
                return offset;
        }

        return null;
    }
}
