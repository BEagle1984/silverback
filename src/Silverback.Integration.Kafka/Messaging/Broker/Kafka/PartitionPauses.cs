// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Pauses and resumes the partitions of a consumer, keeping track of the reasons why each one is paused: the native client is paused
///     by the first reason and resumed when the last one is removed.
/// </summary>
/// <remarks>
///     <para>
///         A partition that is already paused isn't paused again on purpose: librdkafka then saves the position of the last returned record
///         as the one to resume from, which would undo a seek.
///     </para>
///     <para>
///         Not thread-safe: the consumer uses it only while holding its assignment lock.
///     </para>
/// </remarks>
internal sealed class PartitionPauses
{
    private readonly IConfluentConsumerWrapper _client;

    private readonly Dictionary<TopicPartition, PauseReasons> _reasons = [];

    /// <summary>
    ///     Initializes a new instance of the <see cref="PartitionPauses" /> class.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    public PartitionPauses(IConfluentConsumerWrapper client)
    {
        _client = client;
    }

    /// <summary>
    ///     Gets the reasons why the specified partition is paused.
    /// </summary>
    /// <param name="partition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The reasons, or <see cref="PauseReasons.None" /> if the partition isn't paused.
    /// </returns>
    public PauseReasons GetReasons(TopicPartition partition) => _reasons.GetValueOrDefault(partition);

    /// <summary>
    ///     Adds the reason to the specified partitions, pausing the ones that aren't paused yet.
    /// </summary>
    /// <param name="partitions">
    ///     The partitions.
    /// </param>
    /// <param name="reason">
    ///     The reason.
    /// </param>
    /// <exception cref="TopicPartitionException">
    ///     Some partitions couldn't be paused. The reason is added only to the other ones.
    /// </exception>
    public void Pause(IEnumerable<TopicPartition> partitions, PauseReasons reason)
    {
        Dictionary<TopicPartition, PauseReasons> newReasons = [];

        foreach (TopicPartition partition in partitions)
        {
            newReasons[partition] = GetReasons(partition) | reason;
        }

        Update(
            newReasons,
            [.. newReasons.Keys.Where(partition => !_reasons.ContainsKey(partition))],
            _client.Pause);
    }

    /// <summary>
    ///     Removes the reasons from the specified partitions, resuming the ones that are left without any.
    /// </summary>
    /// <param name="partitions">
    ///     The partitions, with the reasons to be removed from each of them.
    /// </param>
    /// <returns>
    ///     The resumed partitions.
    /// </returns>
    /// <exception cref="TopicPartitionException">
    ///     Some partitions couldn't be resumed. The reasons are removed only from the other ones.
    /// </exception>
    public IReadOnlyCollection<TopicPartition> Resume(IReadOnlyDictionary<TopicPartition, PauseReasons> partitions)
    {
        Dictionary<TopicPartition, PauseReasons> newReasons = partitions.ToDictionary(
            entry => entry.Key,
            entry => GetReasons(entry.Key) & ~entry.Value);
        TopicPartition[] resumedPartitions =
            [.. newReasons.Where(entry => entry.Value == PauseReasons.None).Select(entry => entry.Key)];

        Update(newReasons, resumedPartitions, _client.Resume);

        return resumedPartitions;
    }

    /// <summary>
    ///     Forgets every partition, without resuming it. Used when a new native consumer is connected, since none of its partitions is
    ///     paused.
    /// </summary>
    public void Clear() => _reasons.Clear();

    private void Update(
        Dictionary<TopicPartition, PauseReasons> newReasons,
        TopicPartition[] changedPartitions,
        Action<IEnumerable<TopicPartition>> changePartitions)
    {
        try
        {
            if (changedPartitions.Length > 0)
                changePartitions.Invoke(changedPartitions);
        }
        catch (TopicPartitionException ex)
        {
            foreach (TopicPartitionError result in ex.Results.Where(result => result.Error.IsError))
            {
                newReasons.Remove(result.TopicPartition);
            }

            SetReasons(newReasons);

            throw;
        }

        SetReasons(newReasons);
    }

    private void SetReasons(Dictionary<TopicPartition, PauseReasons> newReasons)
    {
        foreach ((TopicPartition partition, PauseReasons reasons) in newReasons)
        {
            if (reasons == PauseReasons.None)
                _reasons.Remove(partition);
            else
                _reasons[partition] = reasons;
        }
    }
}
