// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The states of the partitions that were seen since the native consumer was connected.
/// </summary>
/// <remarks>
///     Not thread-safe: the consumer uses it only while holding its assignment lock.
/// </remarks>
internal sealed class PartitionStates
{
    private readonly Dictionary<TopicPartition, PartitionState> _states = [];

    private readonly bool _processPartitionsIndependently;

    public PartitionStates(bool processPartitionsIndependently)
    {
        _processPartitionsIndependently = processPartitionsIndependently;
    }

    public IReadOnlyCollection<PartitionState> All => _states.Values;

    public IReadOnlyCollection<PartitionState> Assigned => [.. _states.Values.Where(partition => partition.IsAssigned)];

    /// <summary>
    ///     Gets the state of the specified partition, which is created the first time.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The state.
    /// </returns>
    public PartitionState GetOrAdd(TopicPartition topicPartition)
    {
        if (!_states.TryGetValue(topicPartition, out PartitionState? partition))
            _states[topicPartition] = partition = new PartitionState(topicPartition);

        return partition;
    }

    /// <summary>
    ///     Gets the assigned partitions read by the same channel as the specified one.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition, which is included if it's assigned.
    /// </param>
    /// <returns>
    ///     The assigned partitions.
    /// </returns>
    public IReadOnlyCollection<PartitionState> GetAssigned(TopicPartition topicPartition)
    {
        if (!_processPartitionsIndependently)
            return Assigned;

        return GetOrAdd(topicPartition) is { IsAssigned: true } partition ? [partition] : [];
    }

    /// <summary>
    ///     Forgets every partition. Used when a new native consumer is connected, since nothing polled before can be consumed again from it.
    /// </summary>
    public void Clear() => _states.Clear();
}
