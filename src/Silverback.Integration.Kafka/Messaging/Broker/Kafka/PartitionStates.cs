// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Silverback.Messaging.Configuration.Kafka;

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

    private readonly KafkaConsumerConfiguration _configuration;

    public PartitionStates(KafkaConsumerConfiguration configuration)
    {
        _configuration = configuration;
    }

    public IReadOnlyCollection<PartitionState> All => _states.Values;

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
        if (_states.TryGetValue(topicPartition, out PartitionState? partition))
            return partition;

        return _states[topicPartition] = new PartitionState(topicPartition, _configuration.AutoOffsetReset == AutoOffsetReset.Earliest);
    }

    public IReadOnlyCollection<PartitionState> GetAssigned() => [.. _states.Values.Where(partition => partition.IsAssigned)];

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
        if (!_configuration.ProcessPartitionsIndependently)
            return GetAssigned();

        PartitionState partition = GetOrAdd(topicPartition);

        return partition.IsAssigned ? [partition] : [];
    }

    /// <summary>
    ///     Forgets every partition. Used when a new native consumer is connected, since nothing polled before can be consumed again from it.
    /// </summary>
    public void Clear() => _states.Clear();
}
