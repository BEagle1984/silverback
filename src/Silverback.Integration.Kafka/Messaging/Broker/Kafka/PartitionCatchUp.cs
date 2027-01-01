// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Tracks whether a partition is consumed up to its end (see <see cref="CatchUpTracker" />).
/// </summary>
internal sealed class PartitionCatchUp
{
    private EndProgress _endProgress;

    private enum EndProgress
    {
        // Since the partition was assigned or sought back
        NotReached,

        // Whether the partition is still paused there or is being consumed again (e.g. because of a retry)
        Reached,

        // The user resumed the partition at its end
        Passed
    }

    /// <summary>
    ///     Gets a value indicating whether the partition was caught up. For good, since it's enough for the consumer to be caught up.
    /// </summary>
    public bool IsCaughtUp { get; private set; }

    /// <summary>
    ///     Gets a value indicating whether the partition has to be consumed up to its end, also because it's being replayed (see
    ///     <see cref="TryStopAtEnd" />).
    /// </summary>
    public bool MustBeConsumed => !IsCaughtUp || IsReplayed;

    /// <summary>
    ///     Gets the highest offset polled since the partition was assigned, or <c>null</c> if no record was polled.
    /// </summary>
    public long? LastPolledOffset { get; private set; }

    /// <summary>
    ///     Gets the offset after the last record, or <c>null</c> if the end wasn't reached yet.
    /// </summary>
    public Offset? End { get; private set; }

    private bool IsReplayed { get; set; }

    /// <summary>
    ///     Tracks the polled record, also if it's then dropped (e.g. because the partition was sought).
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void OnRecordPolled(Offset offset) => LastPolledOffset = Math.Max(offset, LastPolledOffset ?? offset);

    /// <summary>
    ///     Sets the end that the partition has to be consumed up to, unless it's set already.
    /// </summary>
    /// <param name="offset">
    ///     The offset after the last record.
    /// </param>
    public void SetEnd(Offset offset) => End ??= offset;

    /// <summary>
    ///     Forgets the polled offsets and the end, because the offsets start over (e.g. the topic was recreated).
    /// </summary>
    public void ForgetEnd()
    {
        End = null;
        LastPolledOffset = null;
        _endProgress = EndProgress.NotReached;
    }

    /// <summary>
    ///     Marks the partition as caught up, because every record before its end is resolved, or was waiting for other ones when its channel
    ///     ended.
    /// </summary>
    public void MarkCaughtUp()
    {
        IsCaughtUp = true;
        IsReplayed = false;
    }

    /// <summary>
    ///     Tracks the offset that the partition was sought to: if it precedes the end, the partition must be read up to it again.
    /// </summary>
    /// <param name="offset">
    ///     The offset. If it's a special one, this method must be called again with the actual one, once the client looked it up.
    /// </param>
    public void OnSought(Offset offset)
    {
        if (End is not { } end)
            return;

        if (offset.Value >= 0 && offset.Value < end.Value)
            _endProgress = EndProgress.NotReached;
        else if (_endProgress == EndProgress.NotReached)
            _endProgress = EndProgress.Reached;
    }

    /// <summary>
    ///     Lets the partition be consumed past its end, because the user resumed it. Has no effect if the end wasn't reached yet.
    /// </summary>
    public void OnResumed()
    {
        if (_endProgress == EndProgress.Reached)
            _endProgress = EndProgress.Passed;
    }

    /// <summary>
    ///     Tracks that the partition was read up to its end, and checks whether it must be paused there: always, unless the user resumed it at
    ///     its end and didn't seek it back since. If so, it must be marked as caught up again before <see cref="MustBeConsumed" /> returns
    ///     <c>false</c>, but the consumer can be caught up without it.
    /// </summary>
    /// <returns>
    ///     <c>true</c> if the partition must be paused, otherwise <c>false</c>.
    /// </returns>
    public bool TryStopAtEnd()
    {
        if (_endProgress == EndProgress.Passed)
            return false;

        _endProgress = EndProgress.Reached;
        IsReplayed = true;

        return true;
    }
}
