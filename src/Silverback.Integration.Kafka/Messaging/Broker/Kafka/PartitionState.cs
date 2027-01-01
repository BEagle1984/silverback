// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The state of a partition, and the rules that decide what the <see cref="KafkaConsumer" /> must do with it. It calls neither the client
///     nor the channels: the consumer does what the state decides.
/// </summary>
/// <remarks>
///     It lives as long as the native consumer, and exists also if the partition isn't assigned. Not thread-safe: the consumer uses it only
///     while holding its assignment lock.
/// </remarks>
internal sealed class PartitionState
{
    private Ownership _ownership;

    public PartitionState(TopicPartition topicPartition)
    {
        TopicPartition = topicPartition;
    }

    private enum Ownership
    {
        // Never assigned, lost, or forgotten without being revoked: with the eager protocol, a failed rebalance callback empties the
        // assignment, while what's left of the channels can still be committed and rolled back
        None,

        Assigned,

        Revoked
    }

    public TopicPartition TopicPartition { get; }

    /// <summary>
    ///     Gets a value indicating whether the partition is assigned to the native consumer, remembered from the rebalance callbacks (or from
    ///     the connection, if static) also while the consumer isn't started. The native assignment isn't read instead, since it only changes
    ///     after the callback returns: it misses the partitions being assigned and still lists the ones being revoked.
    /// </summary>
    public bool IsAssigned => _ownership == Ownership.Assigned;

    /// <summary>
    ///     Gets a value indicating whether the partition was revoked and not assigned since. Its records aren't consumed again by this
    ///     consumer.
    /// </summary>
    public bool IsRevoked => _ownership == Ownership.Revoked;

    public void Assign() => _ownership = Ownership.Assigned;

    /// <summary>
    ///     Forgets the assignment, if any, without revoking the partition.
    /// </summary>
    public void Unassign()
    {
        if (IsAssigned)
            _ownership = Ownership.None;
    }

    public void Revoke() => _ownership = Ownership.Revoked;
}
