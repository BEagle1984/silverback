// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Collections.Generic;
using Confluent.Kafka;

namespace Silverback.Tests.Integration.Kafka.TestTypes;

/// <summary>
///     The positions of the partitions, updated like librdkafka does: returning a record sets the position, and a seek unsets it.
/// </summary>
public sealed class ScriptedPositions
{
    private readonly ConcurrentDictionary<TopicPartition, Offset> _positions = new();

    private readonly ConcurrentDictionary<object, bool> _outdatedResults = new();

    /// <summary>
    ///     Marks the result as returned right before the partition was sought, although the script seeks the partition first.
    /// </summary>
    /// <param name="result">
    ///     The result to be returned by the running poll.
    /// </param>
    /// <returns>
    ///     The same result.
    /// </returns>
    public ConsumeResult<byte[]?, byte[]?> ReturnBeforeSeek(ConsumeResult<byte[]?, byte[]?> result)
    {
        _outdatedResults[result] = true;

        return result;
    }

    public ConsumeResult<byte[]?, byte[]?>? Track(ConsumeResult<byte[]?, byte[]?>? result)
    {
        if (result is { IsPartitionEOF: false } && !_outdatedResults.ContainsKey(result))
            _positions[result.TopicPartition] = result.Offset + 1;

        return result;
    }

    public Offset Get(TopicPartition topicPartition) => _positions.GetValueOrDefault(topicPartition, Offset.Unset);

    public void Reset(TopicPartition topicPartition) => _positions.TryRemove(topicPartition, out _);
}
