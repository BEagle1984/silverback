// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Pauses and resumes the partitions of a consumer, according to the reasons why each one is paused: the native client is paused by the
///     first reason and resumed when the last one is removed.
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
    public void Pause(IEnumerable<PartitionState> partitions, PauseReasons reason)
    {
        Dictionary<PartitionState, PauseReasons> newReasons = partitions.Distinct().ToDictionary(
            partition => partition,
            partition => partition.PauseReasons | reason);

        Update(
            newReasons,
            [.. newReasons.Keys.Where(partition => partition.PauseReasons == PauseReasons.None)],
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
    public IReadOnlyCollection<PartitionState> Resume(IReadOnlyDictionary<PartitionState, PauseReasons> partitions)
    {
        Dictionary<PartitionState, PauseReasons> newReasons = partitions.ToDictionary(
            entry => entry.Key,
            entry => entry.Key.PauseReasons & ~entry.Value);
        PartitionState[] resumedPartitions =
            [.. newReasons.Where(entry => entry.Value == PauseReasons.None).Select(entry => entry.Key)];

        Update(newReasons, resumedPartitions, _client.Resume);

        return resumedPartitions;
    }

    /// <summary>
    ///     Replaces the reasons of a partition, pausing or resuming it if necessary.
    /// </summary>
    /// <param name="partition">
    ///     The partition.
    /// </param>
    /// <param name="newReasons">
    ///     The new reasons, which either add to the current ones or remove some of them.
    /// </param>
    public void Change(PartitionState partition, PauseReasons newReasons)
    {
        PauseReasons removedReasons = partition.PauseReasons & ~newReasons;

        if (removedReasons != PauseReasons.None)
            Resume(new Dictionary<PartitionState, PauseReasons> { [partition] = removedReasons });
        else if (newReasons != partition.PauseReasons)
            Pause([partition], newReasons);
    }

    private static void Update(
        Dictionary<PartitionState, PauseReasons> newReasons,
        PartitionState[] changedPartitions,
        Action<IEnumerable<TopicPartition>> changePartitions)
    {
        try
        {
            if (changedPartitions.Length > 0)
                changePartitions.Invoke([.. changedPartitions.Select(partition => partition.TopicPartition)]);
        }
        catch (TopicPartitionException ex)
        {
            HashSet<TopicPartition> failedPartitions =
                [.. ex.Results.Where(result => result.Error.IsError).Select(result => result.TopicPartition)];

            SetReasons(newReasons.Where(entry => !failedPartitions.Contains(entry.Key.TopicPartition)));

            throw;
        }

        SetReasons(newReasons);
    }

    private static void SetReasons(IEnumerable<KeyValuePair<PartitionState, PauseReasons>> newReasons)
    {
        foreach ((PartitionState partition, PauseReasons reasons) in newReasons)
        {
            partition.PauseReasons = reasons;
        }
    }
}
