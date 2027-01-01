// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Tracks whether the consumer caught up with the partitions assigned to it (see <see cref="CatchUpMode" />).
/// </summary>
/// <remarks>
///     A partition is caught up for good when its end was reached and every record before it is resolved. If any of them is waiting for other
///     ones, it's caught up only as long as it's waiting, and for good once its channel is dead. Both are checked by the
///     <see cref="KafkaConsumer" />. The end is set once per assignment: it's reported again when the records are consumed again (e.g. after a
///     rollback), possibly at a higher offset. The consumer is caught up as soon as all the partitions assigned to it until then are, which
///     happens once per connection. The partitions assigned afterward are ignored. With a dynamic assignment, at least one partition must be
///     assigned: a member joining a group may receive an empty assignment first and its partitions in a later rebalance (e.g. with the
///     cooperative sticky assignor). If the consumer must be disconnected once it's caught up, its partitions are tracked until then: they
///     must still be paused at their end, and can still be replayed (e.g. by a callback that delays the disconnection).
/// </remarks>
internal sealed class CatchUpTracker
{
    private readonly bool _isStaticAssignment;

    private readonly System.Threading.Lock _lock = new();

    private readonly Dictionary<TopicPartition, PartitionState> _partitions = [];

    private TaskCompletionSource _caughtUpTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _isReading;

    private bool _isCaughtUp;

    private int _generation;

    public CatchUpTracker(CatchUpMode mode, bool isStaticAssignment)
    {
        Mode = mode;
        _isStaticAssignment = isStaticAssignment;
    }

    private enum EndProgress
    {
        // Since the partition was assigned or sought back
        NotReached,

        // Whether the partition is still paused there or is being consumed again (e.g. because of a retry)
        Reached,

        // The user resumed the partition at its end
        Passed
    }

    public CatchUpMode Mode { get; }

    public bool IsEnabled => Mode != CatchUpMode.None;

    /// <summary>
    ///     Gets a value indicating whether there are partitions that have to be consumed up to their end, also if they are replayed.
    /// </summary>
    public bool IsTracking
    {
        get
        {
            if (!IsEnabled)
                return false;

            lock (_lock)
            {
                return _partitions.Count > 0;
            }
        }
    }

    /// <summary>
    ///     Starts a new catch-up, when a new native consumer is connected.
    /// </summary>
    public void Reset()
    {
        if (!IsEnabled)
            return;

        lock (_lock)
        {
            _partitions.Clear();
            _isReading = false;
            _generation++;

            // The pending waiters keep waiting for the new catch-up
            if (_isCaughtUp)
            {
                _isCaughtUp = false;
                _caughtUpTaskCompletionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    public bool IsCurrent(int generation)
    {
        lock (_lock)
        {
            return _generation == generation;
        }
    }

    /// <summary>
    ///     Adds the assignment that the consumer starts reading to the partitions to catch up with.
    /// </summary>
    /// <param name="partitions">
    ///     The assigned partitions.
    /// </param>
    public void StartReading(IEnumerable<TopicPartition> partitions)
    {
        if (!IsEnabled)
            return;

        lock (_lock)
        {
            if (_isCaughtUp)
                return;

            _isReading = true;
            AddPartitionsCore(partitions);
        }
    }

    /// <summary>
    ///     Prevents the consumer from being caught up until it starts reading its assignment again, or a new native consumer is connected.
    /// </summary>
    /// <remarks>
    ///     Called when partitions are released while the consumer is stopping or must reconnect: it doesn't necessarily read the ones left, and
    ///     might get others.
    /// </remarks>
    public void Suspend()
    {
        lock (_lock)
        {
            _isReading = false;
        }
    }

    /// <summary>
    ///     Adds the partitions being assigned to the ones to catch up with, unless the consumer is caught up already.
    /// </summary>
    /// <param name="partitions">
    ///     The assigned partitions.
    /// </param>
    public void AddPartitions(IEnumerable<TopicPartition> partitions)
    {
        if (!IsEnabled)
            return;

        lock (_lock)
        {
            if (!_isCaughtUp)
                AddPartitionsCore(partitions);
        }
    }

    /// <summary>
    ///     Removes the released partitions from the ones to catch up with.
    /// </summary>
    /// <param name="partitions">
    ///     The partitions that are still assigned.
    /// </param>
    public void RetainPartitions(IEnumerable<TopicPartition> partitions)
    {
        if (!IsEnabled)
            return;

        lock (_lock)
        {
            // A partition that is being replayed can be assigned again before the disconnection: it has to be read up to the same end
            if (_isCaughtUp)
                return;

            foreach (TopicPartition partition in _partitions.Keys.Except(partitions))
            {
                _partitions.Remove(partition);
            }
        }
    }

    /// <summary>
    ///     Tracks the record polled from a partition, also if it's then dropped (e.g. because the partition was sought).
    /// </summary>
    /// <param name="topicPartitionOffset">
    ///     The offset of the polled record.
    /// </param>
    public void OnRecordPolled(TopicPartitionOffset topicPartitionOffset)
    {
        if (!IsEnabled)
            return;

        lock (_lock)
        {
            if (_partitions.TryGetValue(topicPartitionOffset.TopicPartition, out PartitionState? state))
                state.LastPolledOffset = Math.Max(topicPartitionOffset.Offset, state.LastPolledOffset ?? topicPartitionOffset.Offset);
        }
    }

    /// <summary>
    ///     Gets the highest offset polled since the partition was assigned.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset, or <c>null</c> if no record was polled or the partition isn't one of the ones to catch up with.
    /// </returns>
    public long? GetLastPolledOffset(TopicPartition topicPartition)
    {
        lock (_lock)
        {
            return _partitions.TryGetValue(topicPartition, out PartitionState? state) ? state.LastPolledOffset : null;
        }
    }

    /// <summary>
    ///     Sets the end that the partition has to be consumed up to, unless it's set already.
    /// </summary>
    /// <param name="endOffset">
    ///     The offset after the last record.
    /// </param>
    public void SetEnd(TopicPartitionOffset endOffset)
    {
        lock (_lock)
        {
            if (_partitions.TryGetValue(endOffset.TopicPartition, out PartitionState? state))
                state.EndOffset ??= endOffset.Offset;
        }
    }

    /// <summary>
    ///     Gets the end of the partition, also if it's caught up.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset after the last record, or <c>null</c> if the end wasn't reached yet or the partition isn't one of the ones to catch up
    ///     with.
    /// </returns>
    public Offset? GetEnd(TopicPartition topicPartition)
    {
        if (!IsEnabled)
            return null;

        lock (_lock)
        {
            return _partitions.TryGetValue(topicPartition, out PartitionState? state) ? state.EndOffset : null;
        }
    }

    /// <summary>
    ///     Gets the end that the partition has to be consumed up to.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The offset after the last record, or <c>null</c> if the end wasn't reached yet or the partition is caught up (see
    ///     <see cref="IsPartitionCaughtUp" />).
    /// </returns>
    public Offset? GetRemainingEnd(TopicPartition topicPartition)
    {
        lock (_lock)
        {
            return _partitions.TryGetValue(topicPartition, out PartitionState? state) && state.MustBeConsumed ? state.EndOffset : null;
        }
    }

    /// <summary>
    ///     Forgets the polled offsets and the end of a partition, because its offsets start over (e.g. the topic was recreated).
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    public void ForgetEnd(TopicPartition topicPartition)
    {
        lock (_lock)
        {
            if (!_partitions.TryGetValue(topicPartition, out PartitionState? state))
                return;

            state.EndOffset = null;
            state.EndProgress = EndProgress.NotReached;
            state.LastPolledOffset = null;
        }
    }

    /// <summary>
    ///     Returns a value indicating whether the partition doesn't have to be consumed any further, because it's caught up and isn't being
    ///     replayed (see <see cref="MustPauseAtEnd" />), or it isn't one of the partitions to catch up with.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the partition doesn't have to be consumed any further, otherwise <c>false</c>.
    /// </returns>
    public bool IsPartitionCaughtUp(TopicPartition topicPartition)
    {
        if (!IsEnabled)
            return true;

        lock (_lock)
        {
            return !_partitions.TryGetValue(topicPartition, out PartitionState? state) || !state.MustBeConsumed;
        }
    }

    /// <summary>
    ///     Marks the partition as caught up, because every record before its end is resolved, or was waiting for other ones when its channel
    ///     ended.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition, whose end must be set.
    /// </param>
    public void MarkCaughtUp(TopicPartition topicPartition)
    {
        lock (_lock)
        {
            if (_partitions.TryGetValue(topicPartition, out PartitionState? state))
                state.MarkCaughtUp();
        }
    }

    /// <summary>
    ///     Tracks the offset that the user sought the partition to: if it precedes the end, the partition must be read up to it again.
    /// </summary>
    /// <param name="offset">
    ///     The offset. If it's a special one, this method must be called again with the actual one, once the client looked it up.
    /// </param>
    public void OnSought(TopicPartitionOffset offset)
    {
        lock (_lock)
        {
            if (!_partitions.TryGetValue(offset.TopicPartition, out PartitionState? state) || state.EndOffset is not { } endOffset)
                return;

            if (offset.Offset.Value >= 0 && offset.Offset.Value < endOffset.Value)
                state.EndProgress = EndProgress.NotReached;
            else if (state.EndProgress == EndProgress.NotReached)
                state.EndProgress = EndProgress.Reached;
        }
    }

    /// <summary>
    ///     Lets the partition be consumed past its end, because the user resumed it. Has no effect if the end wasn't reached yet.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    public void OnResumed(TopicPartition topicPartition)
    {
        lock (_lock)
        {
            if (_partitions.TryGetValue(topicPartition, out PartitionState? state) && state.EndProgress == EndProgress.Reached)
                state.EndProgress = EndProgress.Passed;
        }
    }

    /// <summary>
    ///     Tracks that the partition was read up to its end, and checks whether it must be paused there: always, unless the user resumed it at
    ///     its end and didn't seek it back since. If so, it must be marked as caught up again before <see cref="IsPartitionCaughtUp" /> returns
    ///     <c>true</c>, but the consumer can be caught up without it.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the partition must be paused, otherwise <c>false</c>.
    /// </returns>
    public bool MustPauseAtEnd(TopicPartition topicPartition)
    {
        lock (_lock)
        {
            if (!_partitions.TryGetValue(topicPartition, out PartitionState? state) || state.EndProgress == EndProgress.Passed)
                return false;

            state.EndProgress = EndProgress.Reached;
            state.IsReplayed = true;

            return true;
        }
    }

    /// <summary>
    ///     Gets the ends of the partitions that were never caught up, once the ends of all the partitions were reached.
    /// </summary>
    /// <returns>
    ///     The partitions and their ends, or <c>null</c> if the consumer can't be caught up yet or is caught up already.
    /// </returns>
    public IReadOnlyCollection<TopicPartitionOffset>? GetRemainingEnds()
    {
        lock (_lock)
        {
            if (_isCaughtUp || !_isReading || _partitions.Count == 0 && !_isStaticAssignment)
                return null;

            List<TopicPartitionOffset> ends = [];

            foreach ((TopicPartition topicPartition, PartitionState state) in _partitions)
            {
                if (state.IsCaughtUp)
                    continue;

                if (state.EndOffset is not { } endOffset)
                    return null;

                ends.Add(new TopicPartitionOffset(topicPartition, endOffset));
            }

            return ends;
        }
    }

    /// <summary>
    ///     Completes the catch-up, when all the partitions with a remaining end (see <see cref="GetRemainingEnds" />) are caught up as well.
    /// </summary>
    /// <returns>
    ///     The notification to be sent.
    /// </returns>
    public CaughtUpNotification Complete()
    {
        lock (_lock)
        {
            _isCaughtUp = true;

            if (Mode == CatchUpMode.Disconnect)
            {
                // The records that are waiting for other ones are left to the next connection
                _partitions.Values.Where(state => !state.IsCaughtUp).ForEach(state => state.MarkCaughtUp());
            }
            else
            {
                _partitions.Clear();
            }

            return new CaughtUpNotification(_generation, _caughtUpTaskCompletionSource);
        }
    }

    public Task WaitUntilCaughtUpAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _caughtUpTaskCompletionSource.Task.WaitAsync(cancellationToken);
        }
    }

    // Must be called holding the lock
    private void AddPartitionsCore(IEnumerable<TopicPartition> partitions)
    {
        foreach (TopicPartition partition in partitions)
        {
            _partitions.TryAdd(partition, new PartitionState());
        }
    }

    public sealed record CaughtUpNotification(int Generation, TaskCompletionSource TaskCompletionSource);

    private sealed class PartitionState
    {
        // For good, since it's enough for the consumer to be caught up
        public bool IsCaughtUp { get; private set; }

        public bool IsReplayed { get; set; }

        public EndProgress EndProgress { get; set; }

        public bool MustBeConsumed => !IsCaughtUp || IsReplayed;

        public long? LastPolledOffset { get; set; }

        public Offset? EndOffset { get; set; }

        public void MarkCaughtUp()
        {
            IsCaughtUp = true;
            IsReplayed = false;
        }
    }
}
