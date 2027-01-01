// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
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

    // The last end of partition handed over to a channel, unless the position was changed since
    private ConsumeResult<byte[]?, byte[]?>? _handedOverEnd;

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
    ///     Gets the catch-up, or <c>null</c> if the partition isn't one of the ones to catch up with.
    /// </summary>
    public PartitionCatchUp? CatchUp { get; private set; }

    /// <summary>
    ///     Gets the offset sought since the current Consume was called, either by the channel started in the meantime or to move the position.
    ///     It's kept while the consumer is stopping.
    /// </summary>
    public Offset? RestartOffset { get; private set; }

    /// <summary>
    ///     Gets the end of partition returned while the position isn't known, because the client is looking it up in the background, until a
    ///     channel can take it. It isn't reported again like the others, since both pausing and seeking the partition would start the lookup
    ///     over, and skip the records produced in the meantime. Also the end that the client doesn't report, because the partition was paused
    ///     when a later record was polled.
    /// </summary>
    public ConsumeResult<byte[]?, byte[]?>? HeldResult { get; private set; }

    /// <summary>
    ///     Gets the number of the poll that the <see cref="HeldResult" /> was held at.
    /// </summary>
    public long HeldAtPoll { get; private set; }

    /// <summary>
    ///     Assigns the partition.
    /// </summary>
    /// <param name="offset">
    ///     The offset that the partition is consumed from, which can be a special one.
    /// </param>
    public void Assign(Offset offset)
    {
        _ownership = Ownership.Assigned;
        ForgetEnds();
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
        Release();
    }

    public void EndRevocation()
    {
        Position = PartitionPosition.None();
        RestartOffset = null;
    }

    /// <summary>
    ///     Releases the partition, which another consumer might be processing already. The position is kept until the next assignment.
    /// </summary>
    public void Lose()
    {
        Unassign();
        Release();
        RestartOffset = null;
    }

    /// <summary>
    ///     Moves the position once the client is sought. What's left of the current channel can still be committed, until the next one starts
    ///     from the offset.
    /// </summary>
    /// <param name="offset">
    ///     The sought offset, which can be a special one.
    /// </param>
    public void MoveTo(Offset offset)
    {
        Position.Seek(offset);
        CatchUp?.OnSought(offset);
        RestartOffset = offset;
        ForgetEnds();
    }

    /// <summary>
    ///     Replaces the position, since a new channel starts from the sought offset. If the client is still looking it up, neither what it
    ///     returns in the meantime nor a held end changes.
    /// </summary>
    public void StartFromSoughtOffset()
    {
        Offset offset = Position.SoughtOffset!.Value;

        if (offset.Value >= 0)
            RestartOffset = offset;

        Position = PartitionPosition.Moved(offset);
    }

    /// <summary>
    ///     Goes back to the offset that the client was sought to, since a new channel consumes the discarded records again.
    /// </summary>
    /// <param name="offset">
    ///     The offset.
    /// </param>
    public void Restart(Offset offset)
    {
        Position.Restart(offset);
        RestartOffset = offset;
        ForgetEnds();
    }

    /// <summary>
    ///     Replaces the position, since the first record precedes the offset that the partition was assigned with.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    public void StartOver(Offset offset) => Position = PartitionPosition.Moved(offset);

    public void ForgetRestartOffset() => RestartOffset = null;

    /// <summary>
    ///     Holds an end of partition until a channel can take it.
    /// </summary>
    /// <param name="endOfPartition">
    ///     The end of partition.
    /// </param>
    /// <param name="pollNumber">
    ///     The number of the current poll.
    /// </param>
    public void Hold(ConsumeResult<byte[]?, byte[]?> endOfPartition, long pollNumber)
    {
        HeldResult = endOfPartition;
        HeldAtPoll = pollNumber;
    }

    public void ForgetHeldResult() => HeldResult = null;

    /// <summary>
    ///     Remembers the end of partition handed over to a channel, to recognize it if the channel dies before reading it.
    /// </summary>
    /// <param name="endOfPartition">
    ///     The end of partition.
    /// </param>
    public void HandOverEnd(ConsumeResult<byte[]?, byte[]?> endOfPartition) => _handedOverEnd = endOfPartition;

    /// <summary>
    ///     Holds the end of partition that a channel didn't read before being dead, unless it's outdated. The client reports it again only if
    ///     the partition is paused or sought, which isn't possible while its position isn't known.
    /// </summary>
    /// <param name="endOfPartition">
    ///     The end of partition.
    /// </param>
    /// <param name="pollNumber">
    ///     The number of the last poll.
    /// </param>
    public void HoldUnreadEnd(ConsumeResult<byte[]?, byte[]?> endOfPartition, long pollNumber)
    {
        if (endOfPartition == _handedOverEnd && Position.IsUnknown && HeldResult == null)
            Hold(endOfPartition, pollNumber);
    }

    public void StartCatchUp() => CatchUp ??= new PartitionCatchUp();

    public void StopCatchUp() => CatchUp = null;

    /// <summary>
    ///     Checks whether the partition is consumed up to its end.
    /// </summary>
    /// <param name="ledger">
    ///     The ledger of the channel registered for the partition, or <c>null</c> if there is none.
    /// </param>
    /// <returns>
    ///     The <see cref="CatchUpProgress" />.
    /// </returns>
    public CatchUpProgress GetCatchUpProgress(DeliveryLedger? ledger)
    {
        if (CatchUp?.End is not { } end)
            return CatchUpProgress.Pending;

        // The records that were skipped by a seek can still be being processed. The ones whose processing was canceled are never resolved, but
        // the channel is unregistered once it's dead.
        if (Position.SoughtOffset is { } soughtOffset)
        {
            return soughtOffset == Offset.End || soughtOffset.Value >= end.Value
                ? GetCatchUpProgress(ledger, ledger?.GetUnresolved() ?? [], false)
                : CatchUpProgress.Pending;
        }

        // Read before the ledger: the records are tracked while holding the lock, but resolved without it. A record found unresolved is then
        // either still waiting or processed meanwhile, whose resolution checks the partition again. There is no tracker if the partition was
        // released while it was being replayed.
        if (Position.Tracker?.GetUnresolvedUntil(end) is not { } unresolvedOffsets)
            return CatchUpProgress.Pending;

        KafkaOffset[] offsets =
        [
            .. unresolvedOffsets.Where(offset => !Position.Tracker.IsLeftOut(offset)).Select(offset => new KafkaOffset(TopicPartition, offset))
        ];

        return GetCatchUpProgress(ledger, offsets, unresolvedOffsets.Count > 0);
    }

    private static CatchUpProgress GetCatchUpProgress(
        DeliveryLedger? ledger,
        IReadOnlyCollection<IBrokerMessageIdentifier> unresolvedRecords,
        bool isAnyLeftOut)
    {
        if (unresolvedRecords.Count == 0)
            return isAnyLeftOut ? CatchUpProgress.Waiting : CatchUpProgress.Completed;

        return ledger?.AreWaitingForInput(unresolvedRecords) == true ? CatchUpProgress.Waiting : CatchUpProgress.Pending;
    }

    private void Release()
    {
        Position.ForgetSoughtOffset();
        ForgetEnds();
    }

    private void ForgetEnds()
    {
        HeldResult = null;
        _handedOverEnd = null;
    }
}
