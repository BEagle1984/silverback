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

    /// <summary>
    ///     Gets or sets the reasons why the partition is paused. Changed only by <see cref="PartitionPauses" />, since it must match the native
    ///     pause, which survives the revocation and the next assignment.
    /// </summary>
    public PauseReasons PauseReasons { get; set; }

    /// <summary>
    ///     Gets the only source of the offsets to be committed, stored, sent to a transaction or sought by a restart.
    /// </summary>
    public PartitionPosition Position { get; private set; } = PartitionPosition.None();

    /// <summary>
    ///     Assigns the partition.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the partition is consumed from, which can be a special one.
    /// </param>
    public void Assign(Offset offset)
    {
        _ownership = Ownership.Assigned;
        Position = PartitionPosition.Assigned(offset);
    }

    /// <summary>
    ///     Assigns the partition statically, without a rebalance. Its position is set by the first record.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the partition is assigned with, which can be a special one.
    /// </param>
    public void AssignStatically(Offset offset)
    {
        _ownership = Ownership.Assigned;
        Position = PartitionPosition.AssignedStatically(offset);
    }

    /// <summary>
    ///     Forgets the assignment, if any, without revoking the partition.
    /// </summary>
    public void Unassign()
    {
        if (IsAssigned)
            _ownership = Ownership.None;
    }

    /// <summary>
    ///     Begins the revocation. What's left of the channel can still be committed until <see cref="EndRevocation" />.
    /// </summary>
    public void BeginRevocation()
    {
        _ownership = Ownership.Revoked;
        Position.ForgetSoughtOffset();
    }

    public void EndRevocation() => Position = PartitionPosition.None();

    /// <summary>
    ///     Releases the partition, which another consumer might be processing already. The position is kept until the next assignment.
    /// </summary>
    public void Lose()
    {
        Unassign();
        Position.ForgetSoughtOffset();
    }

    /// <summary>
    ///     Replaces the position, since a new channel starts from the sought offset.
    /// </summary>
    public void StartFromSoughtOffset() => Position = PartitionPosition.Moved(Position.SoughtOffset!.Value);

    /// <summary>
    ///     Replaces the position, since the first record precedes the offset that the partition was assigned with.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void StartOver(Offset offset) => Position = PartitionPosition.Moved(offset);
}
