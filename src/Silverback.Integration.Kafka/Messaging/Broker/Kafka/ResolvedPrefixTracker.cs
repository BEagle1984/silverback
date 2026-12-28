// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The records of a partition that were handed over to a channel and aren't resolved yet. All the records before the
///     resolved prefix are resolved: it's the first unresolved offset, or the one after the last tracked offset if there is none.
/// </summary>
internal sealed class ResolvedPrefixTracker
{
    // Nothing is called while holding it
    private readonly System.Threading.Lock _lock = new();

    private readonly SortedSet<long> _unresolvedOffsets = [];

    private long? _lastOffset;

    private long? _lastPassedPrefix;

    /// <summary>
    ///     Tracks a record, before it's handed over.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void Track(long offset)
    {
        lock (_lock)
        {
            _unresolvedOffsets.Add(offset);
            _lastOffset = offset;
        }
    }

    /// <summary>
    ///     Marks a record as resolved. An unknown offset is ignored.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void Resolve(long offset)
    {
        lock (_lock)
        {
            _unresolvedOffsets.Remove(offset);
        }
    }

    /// <summary>
    ///     Checks whether the offset to be stored would commit a record that isn't resolved.
    /// </summary>
    /// <param name="offset">
    ///     The offset to be stored, which is the one of the next record to be consumed.
    /// </param>
    /// <returns>
    ///     The resolved prefix, if the offset is past it, otherwise <c>null</c>. Each prefix is returned only once, since every following
    ///     offset is past it as well.
    /// </returns>
    public long? CheckStoredOffset(long offset)
    {
        lock (_lock)
        {
            long? prefix = _unresolvedOffsets.Count > 0 ? _unresolvedOffsets.Min : _lastOffset + 1;

            if (prefix == null || offset <= prefix || prefix == _lastPassedPrefix)
                return null;

            _lastPassedPrefix = prefix;

            return prefix;
        }
    }
}
