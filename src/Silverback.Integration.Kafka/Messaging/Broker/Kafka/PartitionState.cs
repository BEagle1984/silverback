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
    // Like in librdkafka, -2000 is the end of the partition and -2005 the fifth last offset
    private const long EndRelativeOffsetsBase = -2000;

    private readonly bool _isUnsetBeginning;

    private Ownership _ownership;

    // The last end of partition handed over to a channel, unless the position was changed since
    private ConsumeResult<byte[]?, byte[]?>? _handedOverEnd;

    /// <summary>
    ///     Initializes a new instance of the <see cref="PartitionState" /> class.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <param name="isUnsetBeginning">
    ///     Whether the client starts from the beginning of the partition if no offset is set.
    /// </param>
    public PartitionState(TopicPartition topicPartition, bool isUnsetBeginning)
    {
        TopicPartition = topicPartition;
        _isUnsetBeginning = isUnsetBeginning;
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
    ///     Gets a value indicating whether the partition is one of the ones to catch up with, and has to be consumed up to its end.
    /// </summary>
    public bool MustBeConsumedToEnd => CatchUp is { MustBeConsumed: true };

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
    ///     Gets the number that tells the order in which the <see cref="HeldResult" /> of each partition was held.
    /// </summary>
    public long HoldNumber { get; private set; }

    /// <summary>
    ///     Gets the offset to be sought again when the consumer starts, because the end of the partition might have been discarded by the stop:
    ///     it's reported again only after a seek. It's <c>null</c> if any record was polled, if the seek is left to the start of the channel, or
    ///     if the client would have to look up the offset again, skipping the records produced in the meantime.
    /// </summary>
    public Offset? UnreadStartOffset =>
        Position.SoughtOffset == null &&
        Position.Tracker is { IsPolled: false, StartOffset.IsSpecial: false, RestartOffset: null } tracker
            ? tracker.StartOffset
            : null;

    /// <summary>
    ///     Gets the offset that the client must be sought to before the next channel starts, or <c>null</c> if there's nothing to be consumed
    ///     again, or the client is still looking up the sought offset. The sought offset wins over the ones that were rolled back.
    /// </summary>
    public Offset? ChannelStartOffset => Position.SoughtOffset switch
    {
        null => Position.Tracker?.RestartOffset,
        { Value: >= 0 } soughtOffset => soughtOffset,
        _ => null
    };

    /// <summary>
    ///     Gets the reasons that don't keep the partition paused once its next channel starts. The partition paused at its end stays paused if
    ///     it's caught up, since its records don't have to be consumed.
    /// </summary>
    public PauseReasons ReasonsLiftedByStart =>
        MustBeConsumedToEnd ? PauseReasons.Restart | PauseReasons.End : PauseReasons.Restart;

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
    ///     Gets the reasons why the partition must be paused once it's sought. It's paused until a channel is started from the new position,
    ///     except for the offsets that the client looks up in the background: until then, pausing or resuming the partition would start the
    ///     lookup over and skip the records produced in the meantime. In that case the first polled record pauses it, if no channel can take
    ///     it. Neither does it stay paused at its end, if it has to be read again.
    /// </summary>
    /// <param name="offset">
    ///     The offset to be sought, which can be a special one.
    /// </param>
    /// <returns>
    ///     The reasons.
    /// </returns>
    public PauseReasons GetReasonsOnceSought(Offset offset)
    {
        if (offset.Value >= 0)
            return PauseReasons | PauseReasons.Restart;

        return PauseReasons & ~(offset == Offset.End ? PauseReasons.Restart : ReasonsLiftedByStart);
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
    ///     Prepares the position for a new channel, once the client is sought. A sought offset replaces the position, since the records
    ///     before the previous one can be committed again. If the client is still looking it up, neither what it returns in the meantime nor
    ///     a held end changes.
    /// </summary>
    /// <param name="startOffset">
    ///     The <see cref="ChannelStartOffset" /> that the client was sought to, if any.
    /// </param>
    public void OnChannelStarting(Offset? startOffset)
    {
        if (Position.SoughtOffset is { } soughtOffset)
            Position = PartitionPosition.Moved(soughtOffset);
        else if (startOffset != null)
            Position.Restart(startOffset.Value);

        if (startOffset == null)
            return;

        RestartOffset = startOffset;
        ForgetEnds();
    }

    public void ForgetRestartOffset() => RestartOffset = null;

    /// <summary>
    ///     Checks whether <see cref="OnPolled" /> needs the position of the client, to tell whether the record belongs to the offset that the
    ///     client is looking up.
    /// </summary>
    /// <param name="result">
    ///     The polled result.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the position is needed, otherwise <c>false</c>.
    /// </returns>
    public bool NeedsClientPosition(ConsumeResult<byte[]?, byte[]?> result) =>
        IsAssigned && RestartOffset is { Value: < 0 } && !result.IsPartitionEOF;

    /// <summary>
    ///     Decides what to do with a polled result, which is dropped if it's neither taken nor held. Unless the consumer is stopping, the
    ///     partition of a dropped result is then paused or sought, or is already: only this makes the client report the end of a partition
    ///     again.
    /// </summary>
    /// <param name="result">
    ///     The polled record or end of partition.
    /// </param>
    /// <param name="context">
    ///     The state of the consumer.
    /// </param>
    /// <returns>
    ///     The actions to be executed.
    /// </returns>
    public PolledResultActions OnPolled(ConsumeResult<byte[]?, byte[]?> result, PollContext context)
    {
        // The eager revocation doesn't list the partitions added to the assignment by a callback
        if (!IsAssigned)
        {
            HeldResult = null;
            return PolledResultActions.None;
        }

        // Before anything can drop the record
        if (context.IsFirstAttempt && !result.IsPartitionEOF)
            CatchUp?.OnRecordPolled(result.Offset);

        if (RestartOffset is { Value: < 0 } lookupOffset && OnPolledDuringLookup(result, lookupOffset, context) is { } lookupActions)
            return lookupActions;

        if (HeldResult == result)
            return OnHeldResultPolled(context);

        // Reported again after the later record
        HeldResult = null;

        if (!result.IsPartitionEOF && RestartOffset == null && Position.SoughtOffset is { } soughtOffset)
            return LeaveToNextChannel(result.Offset, soughtOffset, context);

        // The partition was sought since Consume was called: nothing tells whether the result was fetched before or after the seek, and a later
        // record must not be processed before the sought one. Tracking it isn't needed, since it's fetched again. If no channel was started
        // from the sought offset yet, the partition is still paused. If the consumer is stopping, the next start seeks it again.
        if (RestartOffset != null || !context.IsStarted && Position.SoughtOffset is { Value: >= 0 })
            return context.IsStarted && Position.SoughtOffset == null ? PolledResultActions.Seek : PolledResultActions.None;

        return result.IsPartitionEOF ? OnEndPolled(result, context) : OnRecordPolled(context);
    }

    /// <summary>
    ///     Tracks a polled record, unless the client must return it again.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the record.
    /// </param>
    /// <param name="canPauseAtEnd">
    ///     Whether the partition can be paused at its end.
    /// </param>
    /// <returns>
    ///     The <see cref="PolledRecordOutcome" />.
    /// </returns>
    public PolledRecordOutcome TrackRecord(Offset offset, bool canPauseAtEnd)
    {
        if (offset < Position.Tracker?.ExpectedOffset)
        {
            // The partition has to be read up to its new end, which is reported after the records that follow
            CatchUp?.ForgetEnd();

            if (Position.Tracker.IsPolled)
                return PolledRecordOutcome.WentBack;

            // No previous record is being processed
            Position = PartitionPosition.Moved(offset);
            Position.Track(offset);
            CatchUp?.OnRecordPolled(offset);

            return PolledRecordOutcome.StartedOver;
        }

        // Only the user lets a partition be consumed past the end it's paused at, but the record can be returned if the partition was resumed
        // to be read again or for the client to look up an offset, which turned out to be past the end
        if (offset >= CatchUp?.End && canPauseAtEnd && TryStopAtEnd())
        {
            if (Position.IsUnknown)
                Position.Restart(offset);

            return PolledRecordOutcome.PastEnd;
        }

        // The client looked up the offset that the partition was sought to
        if (Position.IsUnknown)
            CatchUp?.OnSought(offset);

        Position.Track(offset);

        return PolledRecordOutcome.Tracked;
    }

    /// <summary>
    ///     Tracks the end of the partition. It's a position, not a record to be consumed again after a restart.
    /// </summary>
    /// <param name="offset">
    ///     The offset of the end of partition.
    /// </param>
    public void TrackEnd(Offset offset)
    {
        // Right after the last record, for it to be recognized also if other offsets (e.g. the ones of control records) precede the end
        Offset endOffset = Position.SoughtOffset == null && Position.Tracker is { IsPolled: true } tracker
            ? tracker.ExpectedOffset!.Value
            : offset;

        Position.TrackEnd();
        CatchUp?.SetEnd(endOffset);
    }

    /// <summary>
    ///     Holds an end of partition until a channel can take it.
    /// </summary>
    /// <param name="endOfPartition">
    ///     The end of partition.
    /// </param>
    /// <param name="holdNumber">
    ///     The <see cref="HoldNumber" />.
    /// </param>
    public void Hold(ConsumeResult<byte[]?, byte[]?> endOfPartition, long holdNumber)
    {
        HeldResult = endOfPartition;
        HoldNumber = holdNumber;
    }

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
    /// <param name="holdNumber">
    ///     The <see cref="HoldNumber" />, if it's held.
    /// </param>
    public void HoldUnreadEnd(ConsumeResult<byte[]?, byte[]?> endOfPartition, long holdNumber)
    {
        if (endOfPartition == _handedOverEnd && Position.IsUnknown && HeldResult == null)
            Hold(endOfPartition, holdNumber);
    }

    public void StartCatchUp() => CatchUp ??= new PartitionCatchUp();

    public void StopCatchUp() => CatchUp = null;

    /// <summary>
    ///     Checks whether the partition, which was read up to its end, must be paused there (see
    ///     <see cref="PartitionCatchUp.TryStopAtEnd" />).
    /// </summary>
    /// <returns>
    ///     <c>true</c> if the partition must be paused, otherwise <c>false</c>.
    /// </returns>
    public bool TryStopAtEnd() => CatchUp?.TryStopAtEnd() == true;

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

    private static PolledResultActions OnRecordPolled(PollContext context)
    {
        PolledResultActions trackAction = GetTrackAction(context);

        // Neither dispatched if the channel is still live, since nothing would process it: the next start seeks back to the first unresolved
        // record
        if (!context.IsStarted)
            return trackAction;

        // The next channel seeks back to the record
        return trackAction | (context.IsChannelLive ? PolledResultActions.Take : PolledResultActions.Pause);
    }

    private static PolledResultActions GetTrackAction(PollContext context) =>
        context.IsFirstAttempt ? PolledResultActions.Track : PolledResultActions.None;

    private static CatchUpProgress GetCatchUpProgress(
        DeliveryLedger? ledger,
        IReadOnlyCollection<IBrokerMessageIdentifier> unresolvedRecords,
        bool isAnyLeftOut)
    {
        if (unresolvedRecords.Count == 0)
            return isAnyLeftOut ? CatchUpProgress.Waiting : CatchUpProgress.Completed;

        return ledger?.AreWaitingForInput(unresolvedRecords) == true ? CatchUpProgress.Waiting : CatchUpProgress.Pending;
    }

    private PolledResultActions OnHeldResultPolled(PollContext context)
    {
        if (!context.IsStarted || !context.IsChannelLive)
            return PolledResultActions.None;

        HeldResult = null;

        return PolledResultActions.Track | PolledResultActions.Take;
    }

    // Returns null if the result belongs to the offset that the client looked up, or might at least: nothing tells it for the end of the
    // partition, which is then held until a channel can take it. Until the lookup is completed, pausing or seeking the partition again starts
    // it over, which skips the records produced in the meantime unless the partition was sought to its beginning.
    private PolledResultActions? OnPolledDuringLookup(
        ConsumeResult<byte[]?, byte[]?> result,
        Offset lookupOffset,
        PollContext context)
    {
        // The end of the partition was waiting for the channel to make room when the partition was sought. The seek also unset the position, and
        // only returning a record sets it again.
        if (result.IsPartitionEOF ? !context.IsFirstAttempt : context.ClientPosition != result.Offset + 1)
            return PolledResultActions.None;

        // An old end of partition, if taken for the new one, would complete the catch-up before the replay, and an old record can have set the
        // position too, if the partition was sought while the client was returning it. Seeking to the beginning again leads to the same
        // record or end of partition, whether the lookup was completed or not.
        if (lookupOffset == Offset.Beginning || lookupOffset == Offset.Unset && _isUnsetBeginning)
            return PolledResultActions.Seek;

        if (result.IsPartitionEOF && IsEndBeforeTail(result.Offset, lookupOffset))
            return PolledResultActions.None;

        RestartOffset = null;

        if (result.IsPartitionEOF)
            Hold(result, context.HoldNumber);

        return null;
    }

    // Whether an end of partition precedes the seek, because any of the last records that the partition was sought back to was polled already:
    // it's returned again, followed by another end of partition. Otherwise there might be nothing left to be read, and no other end would
    // follow.
    private bool IsEndBeforeTail(Offset endOfPartition, Offset lookupOffset) =>
        lookupOffset.Value < EndRelativeOffsetsBase &&
        CatchUp?.LastPolledOffset >= endOfPartition - (EndRelativeOffsetsBase - lookupOffset.Value);

    // The record belongs to the position that was sought to, which no channel started from yet. The next channel seeks to it, or to the
    // preceding one that was left to it already.
    private PolledResultActions LeaveToNextChannel(Offset offset, Offset soughtOffset, PollContext context)
    {
        if (soughtOffset.Value < 0)
        {
            Position.Seek(offset);
            CatchUp?.OnSought(offset);
        }

        return context.IsStarted ? PolledResultActions.Pause : PolledResultActions.None;
    }

    private PolledResultActions OnEndPolled(ConsumeResult<byte[]?, byte[]?> endOfPartition, PollContext context)
    {
        // Also while stopping, since it isn't reported again if there's nothing to seek back to
        if (context.IsChannelLive)
            return GetTrackAction(context) | PolledResultActions.Take;

        // The partition can be neither paused nor sought, for its end to be reported again
        bool mustBeHeld = Position.IsUnknown;

        if (mustBeHeld)
            Hold(endOfPartition, context.HoldNumber);

        if (!context.IsStarted)
            return GetTrackAction(context);

        return mustBeHeld ? PolledResultActions.None : PolledResultActions.Pause;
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
