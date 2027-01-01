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

    private readonly PartitionStates _partitions;

    private readonly Func<TopicPartition, DeliveryLedger?> _getLedger;

    // Guards the fields below, which are changed only while holding the assignment lock but can be read without it. Nothing is called while
    // holding it.
    private readonly System.Threading.Lock _lock = new();

    private TaskCompletionSource _caughtUpTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _isReading;

    private bool _isCaughtUp;

    private int _generation;

    /// <summary>
    ///     Initializes a new instance of the <see cref="CatchUpTracker" /> class.
    /// </summary>
    /// <param name="mode">
    ///     The <see cref="CatchUpMode" />.
    /// </param>
    /// <param name="isStaticAssignment">
    ///     Whether the partitions are assigned statically.
    /// </param>
    /// <param name="partitions">
    ///     The states of the partitions.
    /// </param>
    /// <param name="getLedger">
    ///     Returns the ledger of the channel registered for the partition, or <c>null</c> if there is none.
    /// </param>
    public CatchUpTracker(
        CatchUpMode mode,
        bool isStaticAssignment,
        PartitionStates partitions,
        Func<TopicPartition, DeliveryLedger?> getLedger)
    {
        Mode = mode;
        _isStaticAssignment = isStaticAssignment;
        _partitions = partitions;
        _getLedger = getLedger;
    }

    public CatchUpMode Mode { get; }

    public bool IsEnabled => Mode != CatchUpMode.None;

    /// <summary>
    ///     Gets a value indicating whether the partitions have to be consumed up to their end, also if they are replayed.
    /// </summary>
    public bool IsTracking
    {
        get
        {
            lock (_lock)
            {
                return IsEnabled && (Mode == CatchUpMode.Disconnect || !_isCaughtUp);
            }
        }
    }

    /// <summary>
    ///     Starts a new catch-up, when a new native consumer is connected.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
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
    public void StartReading()
    {
        AddPartitions(_partitions.Assigned);

        lock (_lock)
        {
            _isReading = IsEnabled;
        }
    }

    /// <summary>
    ///     Adds the partitions being assigned to the ones to catch up with, unless the consumer is caught up already.
    /// </summary>
    /// <param name="partitions">
    ///     The assigned partitions.
    /// </param>
    public void AddPartitions(IEnumerable<PartitionState> partitions)
    {
        if (IsEnabled && !_isCaughtUp)
            partitions.ForEach(partition => partition.StartCatchUp());
    }

    /// <summary>
    ///     Removes the partitions that aren't assigned anymore from the ones to catch up with.
    /// </summary>
    /// <param name="isReading">
    ///     Whether the consumer keeps reading its assignment. If it's stopping or must reconnect, it doesn't necessarily read the partitions
    ///     left, and might get others: it can't be caught up until it starts reading its assignment again, or a new native consumer is
    ///     connected.
    /// </param>
    public void OnPartitionsReleased(bool isReading)
    {
        // A partition that is being replayed can be assigned again before the disconnection: it has to be read up to the same end
        if (!_isCaughtUp)
            _partitions.All.Where(partition => !partition.IsAssigned).ForEach(partition => partition.StopCatchUp());

        lock (_lock)
        {
            _isReading &= isReading;
        }
    }

    /// <summary>
    ///     Checks whether the specified partitions are caught up, and then whether the consumer is. Must be called whenever a record is read or
    ///     resolved, the end of a partition is reached or its position is moved.
    /// </summary>
    /// <param name="partitions">
    ///     The partitions.
    /// </param>
    /// <returns>
    ///     The notification to be sent if the consumer just caught up, otherwise <c>null</c>.
    /// </returns>
    public CaughtUpNotification? Check(IEnumerable<PartitionState> partitions)
    {
        foreach (PartitionState partition in partitions)
        {
            if (partition.CatchUp is { MustBeConsumed: true } catchUp && GetProgress(partition) == CatchUpProgress.Completed)
                catchUp.MarkCaughtUp();
        }

        if (_isCaughtUp || !_isReading || !IsEveryPartitionCaughtUp())
            return null;

        _partitions.All.ForEach(StopCatchUp);

        lock (_lock)
        {
            _isCaughtUp = true;

            return new CaughtUpNotification(_generation, _caughtUpTaskCompletionSource);
        }
    }

    public CatchUpProgress GetProgress(PartitionState partition) => partition.GetCatchUpProgress(_getLedger.Invoke(partition.TopicPartition));

    public Task WaitUntilCaughtUpAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _caughtUpTaskCompletionSource.Task.WaitAsync(cancellationToken);
        }
    }

    // The records that are waiting for other ones can start being processed at any time, or be rolled back
    private bool IsEveryPartitionCaughtUp()
    {
        bool isAnyAssigned = _isStaticAssignment;

        foreach (PartitionState partition in _partitions.All)
        {
            if (partition.CatchUp == null)
                continue;

            if (!partition.CatchUp.IsCaughtUp && GetProgress(partition) == CatchUpProgress.Pending)
                return false;

            isAnyAssigned = true;
        }

        return isAnyAssigned;
    }

    private void StopCatchUp(PartitionState partition)
    {
        if (Mode != CatchUpMode.Disconnect)
            partition.StopCatchUp();
        else if (partition.CatchUp is { IsCaughtUp: false } catchUp)
            catchUp.MarkCaughtUp(); // The records that are waiting for other ones are left to the next connection
    }

    public sealed record CaughtUpNotification(int Generation, TaskCompletionSource TaskCompletionSource);
}
