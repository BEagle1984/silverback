// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionStateTests
{
    private static readonly TopicPartition Partition = new("topic", 0);

    private static readonly ConsumeResult<byte[]?, byte[]?> EndOfPartition = new() { IsPartitionEOF = true };

    private readonly DeliveryLedger _ledger = new();

    private readonly PartitionState _partition = new(Partition, false);

    [Theory]
    [InlineData("", false, false)]
    [InlineData("assign", true, false)]
    [InlineData("assign,unassign", false, false)]
    [InlineData("assign statically", true, false)]
    [InlineData("assign,lose", false, false)]
    [InlineData("assign,revoke", false, true)]
    [InlineData("assign,revoke,lose", false, true)]
    [InlineData("assign,revoke,assign statically", true, false)]
    [InlineData("assign,revoke,unassign", false, true)]
    [InlineData("assign,revoke,assign", true, false)]
    [InlineData("revoke", false, true)]
    [InlineData("unassign", false, false)]
    public void Ownership_ShouldFollowAssignment(string steps, bool isAssigned, bool isRevoked)
    {
        foreach (string step in steps.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (step)
            {
                case "assign":
                    _partition.Assign(10);
                    break;
                case "assign statically":
                    _partition.AssignStatically(10);
                    break;
                case "unassign":
                    _partition.Unassign();
                    break;
                case "lose":
                    _partition.Lose();
                    break;
                default:
                    _partition.BeginRevocation();
                    _partition.EndRevocation();
                    break;
            }
        }

        _partition.IsAssigned.ShouldBe(isAssigned);
        _partition.IsRevoked.ShouldBe(isRevoked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Assign_ShouldReplacePosition(bool isStatic)
    {
        PartitionPosition previousPosition = AssignAndSeek();

        if (isStatic)
            _partition.AssignStatically(3);
        else
            _partition.Assign(3);

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker?.StartOffset.ShouldBe(new Offset(3));
        _partition.Position.IsUnknown.ShouldBe(isStatic);
    }

    [Fact]
    public void Unassign_ShouldKeepPosition()
    {
        PartitionPosition position = AssignAndSeek();

        _partition.Unassign();

        _partition.Position.ShouldBeSameAs(position);
        position.SoughtOffset.ShouldBe(new Offset(5));
    }

    [Fact]
    public void Revocation_ShouldKeepPositionWithoutSoughtOffsetUntilItEnds()
    {
        PartitionPosition position = AssignAndSeek();

        _partition.BeginRevocation();

        _partition.Position.ShouldBeSameAs(position);
        position.SoughtOffset.ShouldBeNull();

        _partition.EndRevocation();

        _partition.Position.ShouldNotBeSameAs(position);
        _partition.Position.Tracker.ShouldBeNull();
    }

    [Fact]
    public void Lose_ShouldKeepPositionWithoutSoughtOffset()
    {
        PartitionPosition position = AssignAndSeek();

        _partition.Lose();

        _partition.Position.ShouldBeSameAs(position);
        position.SoughtOffset.ShouldBeNull();
    }

    [Theory]
    [InlineData("None")]
    [InlineData("User")]
    public void OnChannelStarting_ShouldReplacePosition_WhenSought(string pauseReasons)
    {
        PartitionPosition previousPosition = AssignAndSeek();
        _partition.PauseReasons = Enum.Parse<PauseReasons>(pauseReasons);

        _partition.OnChannelStarting(_partition.ChannelStartOffset);

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker.ShouldNotBeNull().RestartOffset.ShouldBe(new Offset(5));
        _partition.Position.SoughtOffset.ShouldBeNull();
        _partition.Position.Replacement.ShouldNotBeNull();
        _partition.RestartOffset.ShouldBe(new Offset(5));
    }

    [Fact]
    public void MoveTo_ShouldReplaceEverythingButTracker()
    {
        _partition.Assign(10);
        _partition.Position.Track(10);
        _partition.Hold(EndOfPartition, 1);

        _partition.MoveTo(Offset.Beginning);

        _partition.Position.SoughtOffset.ShouldBe(Offset.Beginning);
        _partition.Position.Tracker.ShouldNotBeNull().Prefix.ShouldBe(new Offset(10));
        _partition.RestartOffset.ShouldBe(Offset.Beginning);
        _partition.HeldResult.ShouldBeNull();
    }

    [Fact]
    public void OnChannelStarting_ShouldKeepRestartOffsetAndHeldResult_WhenClientIsLookingUpOffset()
    {
        _partition.Assign(10);
        _partition.MoveTo(Offset.End);
        _partition.ForgetRestartOffset();
        _partition.Hold(EndOfPartition, 1);

        _partition.OnChannelStarting(_partition.ChannelStartOffset);

        _partition.Position.SoughtOffset.ShouldBeNull();
        _partition.Position.IsUnknown.ShouldBeTrue();
        _partition.RestartOffset.ShouldBeNull();
        _partition.HeldResult.ShouldBe(EndOfPartition);
    }

    [Fact]
    public void OnChannelStarting_ShouldKeepPosition_WhenRecordsAreConsumedAgain()
    {
        PartitionPosition position = AssignAndSeek();
        position.ForgetSoughtOffset();
        position.SetStoredPrefix(20);
        position.Tracker!.TrackRollback(10);
        _partition.Hold(EndOfPartition, 1);

        _partition.OnChannelStarting(_partition.ChannelStartOffset);

        _partition.Position.ShouldBeSameAs(position);
        position.Tracker.ShouldNotBeNull().RestartOffset.ShouldBe(new Offset(10));
        position.IsStored(19).ShouldBeTrue();
        _partition.RestartOffset.ShouldBe(new Offset(10));
        _partition.HeldResult.ShouldBeNull();
    }

    [Fact]
    public void OnChannelStarting_ShouldChangeNothing_WhenThereIsNothingToConsumeAgain()
    {
        _partition.Assign(10);
        PartitionPosition position = _partition.Position;
        ResolvedPrefixTracker? tracker = position.Tracker;
        _partition.Hold(EndOfPartition, 1);

        _partition.OnChannelStarting(_partition.ChannelStartOffset);

        _partition.Position.ShouldBeSameAs(position);
        position.Tracker.ShouldNotBeNull().ShouldBeSameAs(tracker);
        _partition.RestartOffset.ShouldBeNull();
        _partition.HeldResult.ShouldBe(EndOfPartition);
    }

    [Theory]
    [InlineData("assigned", 10L, null)]
    [InlineData("assigned statically", null, null)]
    [InlineData("assigned to special offset", null, null)]
    [InlineData("polled", null, 10L)]
    [InlineData("polled and resolved", null, null)]
    [InlineData("rolled back", null, 10L)]
    [InlineData("restarted", null, 10L)]
    [InlineData("sought", null, 5L)]
    [InlineData("sought to beginning", null, 0L)]
    [InlineData("sought and rolled back", null, 5L)]
    [InlineData("sought to special offset", null, null)]
    [InlineData("sought to special offset and rolled back", null, null)]
    [InlineData("not assigned", null, null)]
    public void StartOffsets_ShouldDependOnPosition(string state, long? expectedUnreadStartOffset, long? expectedChannelStartOffset)
    {
        if (state == "assigned statically")
            _partition.AssignStatically(10);
        else if (state != "not assigned")
            _partition.Assign(state == "assigned to special offset" ? Offset.Stored : 10);

        if (state.StartsWith("polled", StringComparison.Ordinal) || state.EndsWith("rolled back", StringComparison.Ordinal))
            _partition.Position.Track(10);

        if (state == "polled and resolved")
            _partition.Position.Tracker!.Resolve(10);
        else if (state.EndsWith("rolled back", StringComparison.Ordinal))
            _partition.Position.Tracker!.TrackRollback(10);

        if (state == "restarted")
            _partition.OnChannelStarting(10);

        if (state.StartsWith("sought", StringComparison.Ordinal))
        {
            _partition.MoveTo(state switch
            {
                "sought to beginning" => 0,
                "sought" or "sought and rolled back" => 5,
                _ => Offset.Beginning
            });
        }

        (_partition.UnreadStartOffset?.Value).ShouldBe(expectedUnreadStartOffset);
        (_partition.ChannelStartOffset?.Value).ShouldBe(expectedChannelStartOffset);
    }

    // The offsets -1 and -2 are the end and the beginning of the partition
    [Theory]
    [InlineData(0, "None", "pending", "Restart")]
    [InlineData(5, "None", "pending", "Restart")]
    [InlineData(5, "User, End", "pending", "User, Restart, End")]
    [InlineData(-1, "User, Restart, End", "pending", "User, End")]
    [InlineData(-2, "User, Restart, End", "pending", "User")]
    [InlineData(-2, "User, Restart, End", "caught up", "User, End")]
    [InlineData(-2, "User, Restart, End", "replayed", "User")]
    [InlineData(-2, "User, Restart, End", "none", "User, End")]
    public void GetReasonsOnceSought_ShouldDependOnOffsetAndCatchUp(long offset, string reasons, string catchUp, string expectedReasons)
    {
        StartCatchUp(catchUp);
        _partition.PauseReasons = Enum.Parse<PauseReasons>(reasons);

        _partition.GetReasonsOnceSought(offset).ShouldBe(Enum.Parse<PauseReasons>(expectedReasons));
    }

    [Theory]
    [InlineData("none", "Restart")]
    [InlineData("pending", "Restart, End")]
    [InlineData("caught up", "Restart")]
    [InlineData("replayed", "Restart, End")]
    public void ReasonsLiftedByStart_ShouldIncludeEnd_WhenPartitionMustBeConsumed(string catchUp, string expectedReasons)
    {
        StartCatchUp(catchUp);

        _partition.ReasonsLiftedByStart.ShouldBe(Enum.Parse<PauseReasons>(expectedReasons));
        _partition.MustBeConsumedToEnd.ShouldBe(expectedReasons != "Restart");
    }

    [Fact]
    public void TryStopAtEnd_ShouldReturnTrue_OnlyWhileCatchingUpAndNotResumed()
    {
        _partition.TryStopAtEnd().ShouldBeFalse();

        _partition.StartCatchUp();

        _partition.TryStopAtEnd().ShouldBeTrue();

        _partition.CatchUp!.OnResumed();

        _partition.TryStopAtEnd().ShouldBeFalse();
    }

    [Fact]
    public void Hold_ShouldReplaceHeldResult()
    {
        ConsumeResult<byte[]?, byte[]?> newerEndOfPartition = new() { IsPartitionEOF = true };
        _partition.Hold(EndOfPartition, 1);

        _partition.Hold(newerEndOfPartition, 2);

        _partition.HeldResult.ShouldBe(newerEndOfPartition);
        _partition.HoldNumber.ShouldBe(2);
    }

    [Fact]
    public void HoldUnreadEnd_ShouldHoldLastEndHandedOver()
    {
        ConsumeResult<byte[]?, byte[]?> previousEndOfPartition = new() { IsPartitionEOF = true };
        _partition.Assign(Offset.Unset);
        _partition.HandOverEnd(previousEndOfPartition);
        _partition.HandOverEnd(EndOfPartition);

        _partition.HoldUnreadEnd(previousEndOfPartition, 3);

        _partition.HeldResult.ShouldBeNull();

        _partition.HoldUnreadEnd(EndOfPartition, 3);

        _partition.HeldResult.ShouldBe(EndOfPartition);
        _partition.HoldNumber.ShouldBe(3);
    }

    [Fact]
    public void HoldUnreadEnd_ShouldNotHold_WhenPositionIsKnown()
    {
        _partition.Assign(10);
        _partition.HandOverEnd(EndOfPartition);

        _partition.HoldUnreadEnd(EndOfPartition, 1);

        _partition.HeldResult.ShouldBeNull();
    }

    [Fact]
    public void HoldUnreadEnd_ShouldNotHold_WhenLaterEndIsHeld()
    {
        ConsumeResult<byte[]?, byte[]?> laterEndOfPartition = new() { IsPartitionEOF = true };
        _partition.Assign(Offset.Unset);
        _partition.HandOverEnd(EndOfPartition);
        _partition.Hold(laterEndOfPartition, 2);

        _partition.HoldUnreadEnd(EndOfPartition, 3);

        _partition.HeldResult.ShouldBe(laterEndOfPartition);
    }

    [Theory]
    [InlineData("assign")]
    [InlineData("revoke")]
    [InlineData("lose")]
    [InlineData("move")]
    [InlineData("restart")]
    public void HoldUnreadEnd_ShouldNotHold_WhenPositionWasChanged(string change)
    {
        _partition.Assign(Offset.Unset);
        _partition.HandOverEnd(EndOfPartition);

        switch (change)
        {
            case "assign":
                _partition.Assign(Offset.Unset);
                break;
            case "revoke":
                _partition.BeginRevocation();
                break;
            case "lose":
                _partition.Lose();
                break;
            case "move":
                _partition.MoveTo(Offset.Beginning);
                break;
            default:
                _partition.OnChannelStarting(Offset.Unset);
                break;
        }

        _partition.Position.IsUnknown.ShouldBeTrue();
        _partition.HoldUnreadEnd(EndOfPartition, 1);

        _partition.HeldResult.ShouldBeNull();
    }

    [Fact]
    public void StartCatchUp_ShouldKeepCurrentOne()
    {
        _partition.StartCatchUp();
        PartitionCatchUp? catchUp = _partition.CatchUp;
        _partition.StartCatchUp();

        _partition.CatchUp.ShouldNotBeNull().ShouldBeSameAs(catchUp);

        _partition.StopCatchUp();

        _partition.CatchUp.ShouldBeNull();
    }

    [Theory]
    [InlineData(5, false, true)]
    [InlineData(5, true, true)]
    [InlineData(10, false, false)]
    [InlineData(10, true, false)]
    public void MoveTo_ShouldRequirePartitionToStopAtEndAgain_WhenSoughtBack(long offset, bool isCaughtUp, bool expected)
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(10);
        _partition.CatchUp.TryStopAtEnd();

        if (isCaughtUp)
            _partition.CatchUp.MarkCaughtUp();

        _partition.CatchUp.OnResumed();

        _partition.MoveTo(offset);

        _partition.CatchUp.TryStopAtEnd().ShouldBe(expected);
    }

    [Fact]
    public void GetCatchUpProgress_ShouldReturnPending_UntilEndIsReached()
    {
        _partition.Assign(10);
        _partition.GetCatchUpProgress(_ledger).ShouldBe(CatchUpProgress.Pending);

        _partition.StartCatchUp();
        _partition.Position.Track(10);
        _partition.Position.Tracker!.Resolve(10);

        _partition.GetCatchUpProgress(_ledger).ShouldBe(CatchUpProgress.Pending);

        _partition.CatchUp!.SetEnd(11);

        _partition.GetCatchUpProgress(_ledger).ShouldBe(CatchUpProgress.Completed);
    }

    [Theory]
    [InlineData("processing", "Pending")]
    [InlineData("processing,waiting", "Pending")]
    [InlineData("waiting", "Waiting")]
    [InlineData("waiting,resolved", "Waiting")]
    [InlineData("left out", "Waiting")]
    [InlineData("left out,processing", "Pending")]
    [InlineData("resolved,resolved", "Completed")]
    [InlineData("rolled back", "Pending")]
    public void GetCatchUpProgress_ShouldDependOnRecordsBeforeEnd(string records, string expectedProgress)
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        PollUntilEnd(records.Split(','));

        _partition.GetCatchUpProgress(_ledger).ToString().ShouldBe(expectedProgress);
    }

    // E.g. released while it was being replayed
    [Fact]
    public void GetCatchUpProgress_ShouldReturnPending_WhenThereIsNoPosition()
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        PollUntilEnd("resolved");
        _partition.BeginRevocation();
        _partition.EndRevocation();

        _partition.GetCatchUpProgress(_ledger).ShouldBe(CatchUpProgress.Pending);
    }

    [Fact]
    public void GetCatchUpProgress_ShouldReturnPending_WhenRecordIsUnresolvedAndThereIsNoChannel()
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        PollUntilEnd("waiting");

        _partition.GetCatchUpProgress(null).ShouldBe(CatchUpProgress.Pending);
    }

    // The skipped records can still be being processed, also the ones of other partitions read by the same channel
    [Theory]
    [InlineData(0, "", "Pending")]
    [InlineData(1, "", "Completed")]
    [InlineData(2, "", "Completed")]
    [InlineData(-1, "", "Completed")] // End
    [InlineData(-2, "", "Pending")] // Beginning
    [InlineData(-1, "processing", "Pending")]
    [InlineData(-1, "waiting", "Waiting")]
    [InlineData(1, "waiting", "Waiting")]
    [InlineData(0, "waiting", "Pending")]
    public void GetCatchUpProgress_ShouldDependOnSoughtOffsetAndSkippedRecords(long offset, string record, string expectedProgress)
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(1);

        if (record.Length > 0)
            AddToLedger(new KafkaOffset(new TopicPartition("topic", 1), 7), record == "waiting");

        _partition.MoveTo(offset);

        _partition.GetCatchUpProgress(_ledger).ToString().ShouldBe(expectedProgress);
        _partition.GetCatchUpProgress(null).ShouldBe(offset is 0 or -2 ? CatchUpProgress.Pending : CatchUpProgress.Completed);
    }

    // The restart offset tells that the result of the current poll can precede the seek
    [Theory]
    [InlineData("assign", true)]
    [InlineData("begin revocation", false)]
    [InlineData("lose", false)]
    public void Transition_ShouldForgetHeldResult(string transition, bool keepsRestartOffset)
    {
        _partition.Assign(10);
        _partition.MoveTo(5);
        _partition.Hold(EndOfPartition, 1);

        switch (transition)
        {
            case "assign":
                _partition.Assign(20);
                break;
            case "begin revocation":
                _partition.BeginRevocation();
                break;
            default:
                _partition.Lose();
                break;
        }

        (_partition.RestartOffset != null).ShouldBe(keepsRestartOffset);
        _partition.HeldResult.ShouldBeNull();
    }

    // The eager revocation doesn't list the partitions added to the assignment by a callback
    [Fact]
    public void OnPolled_ShouldDropResultAndHeldOne_WhenPartitionIsNotAssigned()
    {
        _partition.StartCatchUp();
        _partition.Hold(EndOfPartition, 1);

        PolledResultActions actions = _partition.OnPolled(CreateRecord(5), new PollContext(2, true, true, true));

        actions.ShouldBe(PolledResultActions.None);
        _partition.HeldResult.ShouldBeNull();
        _partition.CatchUp!.LastPolledOffset.ShouldBeNull();
    }

    [Fact]
    public void OnPolled_ShouldRememberHighestOffset_OnlyForRecordsJustPolled()
    {
        _partition.Assign(0);
        _partition.StartCatchUp();

        _partition.OnPolled(CreateEnd(7), new PollContext(1, true, true, true));
        _partition.CatchUp!.LastPolledOffset.ShouldBeNull();

        _partition.OnPolled(CreateRecord(7), new PollContext(1, false, true, true));
        _partition.CatchUp.LastPolledOffset.ShouldBeNull();

        _partition.OnPolled(CreateRecord(7), new PollContext(1, true, true, true));
        _partition.CatchUp.LastPolledOffset.ShouldBe(7);

        _partition.Position.Track(7);
        _partition.OnPolled(CreateRecord(8), new PollContext(1, true, true, true));
        _partition.CatchUp.LastPolledOffset.ShouldBe(8);

        // Dropped, since the partition was sought in the meantime
        _partition.MoveTo(0);
        _partition.OnPolled(CreateRecord(9), new PollContext(1, true, true, true)).ShouldBe(PolledResultActions.None);
        _partition.CatchUp.LastPolledOffset.ShouldBe(9);
    }

    [Theory]
    [InlineData("not assigned", false, false)]
    [InlineData("assigned", false, false)]
    [InlineData("sought", false, false)]
    [InlineData("sought to special offset", false, true)]
    [InlineData("sought to special offset", true, false)]
    [InlineData("sought to special offset and unassigned", false, false)]
    public void NeedsClientPosition_ShouldReturnTrue_ForRecordDuringLookup(string state, bool isEnd, bool expected)
    {
        if (state != "not assigned")
            _partition.Assign(10);

        if (state.StartsWith("sought", StringComparison.Ordinal))
            _partition.MoveTo(state == "sought" ? 0 : Offset.End);

        if (state.EndsWith("unassigned", StringComparison.Ordinal))
            _partition.Unassign();

        _partition.NeedsClientPosition(isEnd ? CreateEnd(10) : CreateRecord(10)).ShouldBe(expected);
    }

    // The offsets -1 and -2 are the end and the beginning of the partition, -2003 the third last one. The last record polled before the seek
    // has the offset 9.
    [Theory]
    [InlineData(-1, false, 20, 21L, true, "Track, Take")]
    [InlineData(-1, false, 20, -1001L, true, "None")]
    [InlineData(-1, false, 20, 10L, true, "None")]
    [InlineData(-1, false, 20, null, true, "None")]
    [InlineData(-1, true, 10, null, true, "Track, Take")]
    [InlineData(-1, true, 10, null, false, "None")] // It was waiting for the channel to make room
    [InlineData(-1001, true, 10, null, true, "Track, Take")] // Unset, which isn't the beginning
    [InlineData(-2, false, 0, 1L, true, "Seek")]
    [InlineData(-2, false, 20, 10L, true, "None")]
    [InlineData(-2, true, 10, null, true, "Seek")]
    [InlineData(-2, true, 10, null, false, "None")]
    [InlineData(-2003, true, 10, null, true, "None")] // One of the last three records was polled already
    [InlineData(-2003, true, 12, null, true, "None")]
    [InlineData(-2003, true, 13, null, true, "Track, Take")]
    [InlineData(-2003, false, 10, 11L, true, "Track, Take")]
    public void OnPolled_ShouldDropResultsPrecedingLookup(
        long soughtOffset,
        bool isEnd,
        long offset,
        long? clientPosition,
        bool isFirstAttempt,
        string expectedActions)
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        _partition.CatchUp!.OnRecordPolled(9);
        _partition.MoveTo(soughtOffset);
        _partition.OnChannelStarting(null);

        PolledResultActions actions = _partition.OnPolled(
            isEnd ? CreateEnd(offset) : CreateRecord(offset),
            new PollContext(1, isFirstAttempt, true, true, clientPosition));

        actions.ToString().ShouldBe(expectedActions);
        (_partition.RestartOffset == null).ShouldBe(expectedActions == "Track, Take");
        _partition.HeldResult.ShouldBeNull();
    }

    [Fact]
    public void OnPolled_ShouldTakeEndAfterSeekToTail_WhenHighestOffsetIsNotTracked()
    {
        _partition.Assign(0);
        _partition.MoveTo(-2003);
        _partition.OnChannelStarting(null);

        PolledResultActions actions = _partition.OnPolled(CreateEnd(10), new PollContext(1, true, true, true));

        actions.ShouldBe(PolledResultActions.Track | PolledResultActions.Take);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public void OnPolled_ShouldHoldEndFollowingLookup_UntilChannelCanTakeIt(bool isStarted, bool isChannelLive, bool isCatchingUp)
    {
        ConsumeResult<byte[]?, byte[]?> endOfPartition = CreateEnd(10);
        _partition.Assign(0);
        StartCatchUp(isCatchingUp ? "pending" : "none");
        _partition.MoveTo(Offset.End);

        _partition.OnPolled(endOfPartition, new PollContext(3, true, isStarted, isChannelLive)).ShouldBe(PolledResultActions.None);

        _partition.HeldResult.ShouldBe(endOfPartition);
        _partition.HoldNumber.ShouldBe(3);

        _partition.OnPolled(endOfPartition, new PollContext(4, true, isStarted, isChannelLive)).ShouldBe(PolledResultActions.None);

        _partition.HeldResult.ShouldBe(endOfPartition);
        _partition.HoldNumber.ShouldBe(3);

        _partition.OnPolled(endOfPartition, new PollContext(5, true, true, true))
            .ShouldBe(PolledResultActions.Track | PolledResultActions.Take);

        _partition.HeldResult.ShouldBeNull();
    }

    // It's reported again after the later record
    [Fact]
    public void OnPolled_ShouldForgetHeldResult_WhenAnotherResultIsPolled()
    {
        _partition.Assign(Offset.Unset);
        _partition.Hold(EndOfPartition, 1);

        PolledResultActions actions = _partition.OnPolled(CreateRecord(5), new PollContext(2, true, true, true));

        actions.ShouldBe(PolledResultActions.Track | PolledResultActions.Take);
        _partition.HeldResult.ShouldBeNull();
    }

    [Theory]
    [InlineData(0, true, true, false, 0, "Pause")]
    [InlineData(0, false, true, false, 0, "None")]
    [InlineData(5, true, true, false, 5, "Pause")]
    [InlineData(-1, true, true, false, 20, "Pause")]
    [InlineData(-1, true, true, true, 20, "Pause")]
    [InlineData(-1, true, false, false, 20, "Pause")]
    [InlineData(-1, true, false, true, 20, "Pause")]
    [InlineData(-1, false, true, false, 20, "None")]
    public void OnPolled_ShouldLeaveRecordToNextChannel_WhenSought(
        long soughtOffset,
        bool isStarted,
        bool isChannelLive,
        bool isReadToEndBefore,
        long expectedSoughtOffset,
        string expectedActions)
    {
        _partition.Assign(10);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(30);

        if (isReadToEndBefore)
        {
            _partition.Position.Track(29);
            _partition.CatchUp.MarkCaughtUp();
        }

        _partition.CatchUp.OnSought(Offset.End);
        _partition.CatchUp.OnResumed();
        _partition.Position.Seek(soughtOffset);

        _partition.OnPolled(CreateRecord(20), new PollContext(1, true, isStarted, isChannelLive)).ToString().ShouldBe(expectedActions);
        _partition.OnPolled(CreateRecord(21), new PollContext(2, true, isStarted, isChannelLive)).ToString().ShouldBe(expectedActions);

        _partition.Position.SoughtOffset.ShouldBe(new Offset(expectedSoughtOffset));
        _partition.CatchUp.TryStopAtEnd().ShouldBe(soughtOffset == -1); // The record precedes the end
    }

    [Fact]
    public void OnPolled_ShouldLeaveRecordToNextChannel_WhenNotCatchingUp()
    {
        _partition.Assign(10);
        _partition.Position.Seek(Offset.End);

        _partition.OnPolled(CreateRecord(20), new PollContext(1, true, true, false)).ShouldBe(PolledResultActions.Pause);

        _partition.Position.SoughtOffset.ShouldBe(new Offset(20));
    }

    // The result might have been fetched before the seek
    [Theory]
    [InlineData(false, true, true, "Seek")]
    [InlineData(true, true, true, "Seek")]
    [InlineData(false, false, true, "None")]
    [InlineData(true, false, true, "None")]
    [InlineData(false, true, false, "None")]
    [InlineData(true, true, false, "None")]
    [InlineData(true, false, false, "None")]
    public void OnPolled_ShouldDropResult_WhenSoughtSinceLastPoll(
        bool isEnd,
        bool isStarted,
        bool isChannelStarted,
        string expectedActions)
    {
        _partition.Assign(10);
        _partition.MoveTo(0);

        if (isChannelStarted)
            _partition.OnChannelStarting(_partition.ChannelStartOffset);

        PolledResultActions actions = _partition.OnPolled(
            isEnd ? CreateEnd(20) : CreateRecord(20),
            new PollContext(1, true, isStarted, true));

        actions.ToString().ShouldBe(expectedActions);
        _partition.RestartOffset.ShouldBe(new Offset(0));
        _partition.HeldResult.ShouldBeNull();
    }

    // The next start seeks the partition, which makes the client report the end again, unless the client is looking up the offset
    [Theory]
    [InlineData(0, false, false, "None", false)]
    [InlineData(5, true, false, "Pause", false)]
    [InlineData(-1, true, false, "None", true)]
    [InlineData(-1, true, true, "None", true)]
    [InlineData(-1, false, false, "Track", true)]
    [InlineData(-1, false, true, "Track", true)]
    public void OnPolled_ShouldHoldEndOnlyDuringLookup_WhenSoughtBeforeLastPoll(
        long soughtOffset,
        bool isStarted,
        bool isRecordPolledBefore,
        string expectedActions,
        bool isHeld)
    {
        ConsumeResult<byte[]?, byte[]?> endOfPartition = CreateEnd(20);
        _partition.Assign(10);

        if (isRecordPolledBefore)
            _partition.Position.Track(10);

        _partition.MoveTo(soughtOffset);
        _partition.ForgetRestartOffset();

        _partition.OnPolled(endOfPartition, new PollContext(1, true, isStarted, false)).ToString().ShouldBe(expectedActions);

        _partition.HeldResult.ShouldBe(isHeld ? endOfPartition : null);
        _partition.Position.SoughtOffset.ShouldBe(new Offset(soughtOffset));
    }

    [Theory]
    [InlineData(true, true, true, "Track, Take")]
    [InlineData(false, true, true, "Take")]
    [InlineData(true, true, false, "Track, Pause")]
    [InlineData(false, true, false, "Pause")]
    [InlineData(true, false, true, "Track")]
    [InlineData(false, false, true, "None")]
    [InlineData(true, false, false, "Track")]
    [InlineData(false, false, false, "None")]
    public void OnPolled_ShouldTakeRecord_WhenStartedAndChannelIsLive(
        bool isFirstAttempt,
        bool isStarted,
        bool isChannelLive,
        string expectedActions)
    {
        _partition.Assign(10);

        PolledResultActions actions = _partition.OnPolled(
            CreateRecord(10),
            new PollContext(1, isFirstAttempt, isStarted, isChannelLive));

        actions.ToString().ShouldBe(expectedActions);
    }

    // Held if the position isn't known, since the partition can be neither paused nor sought for the client to report the end again
    [Theory]
    [InlineData(10, true, true, true, "Track, Take", false)]
    [InlineData(10, false, true, true, "Take", false)]
    [InlineData(10, true, false, true, "Track, Take", false)]
    [InlineData(10, false, false, true, "Take", false)]
    [InlineData(10, true, true, false, "Pause", false)]
    [InlineData(10, false, true, false, "Pause", false)]
    [InlineData(10, true, false, false, "Track", false)]
    [InlineData(10, false, false, false, "None", false)]
    [InlineData(-1, true, true, true, "Track, Take", false)]
    [InlineData(-1, true, true, false, "None", true)]
    [InlineData(-1, false, true, false, "None", true)]
    [InlineData(-1, true, false, false, "Track", true)]
    [InlineData(-1, false, false, false, "None", true)]
    [InlineData(-1, true, false, true, "Track, Take", false)]
    public void OnPolled_ShouldTakeEnd_WhenChannelIsLive(
        long position,
        bool isFirstAttempt,
        bool isStarted,
        bool isChannelLive,
        string expectedActions,
        bool isHeld)
    {
        ConsumeResult<byte[]?, byte[]?> endOfPartition = CreateEnd(10);
        _partition.Assign(position);

        PolledResultActions actions = _partition.OnPolled(
            endOfPartition,
            new PollContext(6, isFirstAttempt, isStarted, isChannelLive));

        actions.ToString().ShouldBe(expectedActions);
        _partition.HeldResult.ShouldBe(isHeld ? endOfPartition : null);
        _partition.HoldNumber.ShouldBe(isHeld ? 6 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrackRecord_ShouldTellCatchUpWhereLookupEnded(bool isCaughtUp)
    {
        _partition.Assign(Offset.End);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(10);
        _partition.CatchUp.TryStopAtEnd();

        if (isCaughtUp)
            _partition.CatchUp.MarkCaughtUp();

        _partition.CatchUp.OnResumed();

        _partition.TrackRecord(5, true).ShouldBe(PolledRecordOutcome.Tracked);

        _partition.Position.Tracker!.ExpectedOffset.ShouldBe(new Offset(6));
        _partition.CatchUp.TryStopAtEnd().ShouldBeTrue();
    }

    [Fact]
    public void TrackRecord_ShouldTrackFirstRecord_WhenAssignedStatically()
    {
        _partition.AssignStatically(3);

        _partition.TrackRecord(5, true).ShouldBe(PolledRecordOutcome.Tracked);

        _partition.Position.Tracker!.StartOffset.ShouldBe(new Offset(5));
        _partition.Position.Tracker.ExpectedOffset.ShouldBe(new Offset(6));
    }

    [Fact]
    public void TrackRecord_ShouldNotTellCatchUp_WhenPositionIsKnown()
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(10);
        _partition.CatchUp.TryStopAtEnd();
        _partition.CatchUp.OnResumed();

        _partition.TrackRecord(5, true).ShouldBe(PolledRecordOutcome.Tracked);

        _partition.CatchUp.TryStopAtEnd().ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrackRecord_ShouldNotTrack_WhenOffsetWentBackAfterPoll(bool isCatchingUp)
    {
        _partition.Assign(0);
        _partition.TrackRecord(10, false);

        if (isCatchingUp)
        {
            _partition.StartCatchUp();
            _partition.CatchUp!.OnRecordPolled(10);
            _partition.CatchUp.SetEnd(11);
        }

        PartitionPosition position = _partition.Position;

        _partition.TrackRecord(3, true).ShouldBe(PolledRecordOutcome.WentBack);

        _partition.Position.ShouldBeSameAs(position);
        position.Tracker!.ExpectedOffset.ShouldBe(new Offset(11));
        (_partition.CatchUp?.End).ShouldBeNull();
        (_partition.CatchUp?.LastPolledOffset).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrackRecord_ShouldReplacePosition_WhenOffsetWentBackBeforeAnyPoll(bool isCatchingUp)
    {
        _partition.Assign(10);

        if (isCatchingUp)
        {
            _partition.StartCatchUp();
            _partition.CatchUp!.OnRecordPolled(15);
            _partition.CatchUp.SetEnd(1);
        }

        PartitionPosition previousPosition = _partition.Position;

        _partition.TrackRecord(3, true).ShouldBe(PolledRecordOutcome.StartedOver);

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker.ShouldNotBeNull().StartOffset.ShouldBe(new Offset(3));
        _partition.Position.Tracker.ExpectedOffset.ShouldBe(new Offset(4));
        _partition.Position.Replacement.ShouldNotBeNull();
        (_partition.CatchUp?.End).ShouldBeNull();
        (_partition.CatchUp?.LastPolledOffset).ShouldBe(isCatchingUp ? 3 : null);
    }

    [Theory]
    [InlineData(10, 11, true, "PastEnd")]
    [InlineData(10, 10, true, "PastEnd")]
    [InlineData(-1, 11, true, "PastEnd")]
    [InlineData(5, 9, true, "Tracked")]
    [InlineData(10, 10, false, "Tracked")]
    public void TrackRecord_ShouldStopAtEnd(long position, long offset, bool canPauseAtEnd, string expectedOutcome)
    {
        _partition.Assign(position);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(10);
        _partition.CatchUp.MarkCaughtUp();

        _partition.TrackRecord(offset, canPauseAtEnd).ToString().ShouldBe(expectedOutcome);

        ResolvedPrefixTracker tracker = _partition.Position.Tracker.ShouldNotBeNull();
        tracker.IsPolled.ShouldBe(expectedOutcome == "Tracked");
        _partition.Position.IsUnknown.ShouldBeFalse();
        _partition.CatchUp.MustBeConsumed.ShouldBe(expectedOutcome == "PastEnd");

        if (position == -1)
            tracker.RestartOffset.ShouldBe(new Offset(11));
    }

    [Fact]
    public void TrackRecord_ShouldTrackRecordPastEnd_WhenPartitionWasResumedThere()
    {
        _partition.Assign(10);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(10);
        _partition.CatchUp.TryStopAtEnd();
        _partition.CatchUp.OnResumed();

        _partition.TrackRecord(10, true).ShouldBe(PolledRecordOutcome.Tracked);
    }

    // The end can be preceded by other offsets (e.g. the ones of control records)
    [Theory]
    [InlineData("polled", 11)]
    [InlineData("not polled", 15)]
    [InlineData("sought", 15)]
    [InlineData("assigned statically", 15)]
    public void TrackEnd_ShouldSetEndRightAfterLastRecord(string state, long expectedEnd)
    {
        if (state == "assigned statically")
            _partition.AssignStatically(Offset.Unset);
        else
            _partition.Assign(10);

        if (state is "polled" or "sought")
            _partition.TrackRecord(10, false);

        if (state == "sought")
            _partition.MoveTo(Offset.End);

        _partition.StartCatchUp();

        _partition.TrackEnd(15);

        _partition.CatchUp!.End.ShouldBe(new Offset(expectedEnd));
    }

    [Fact]
    public void TrackEnd_ShouldSetPosition_WhenItIsNotKnown()
    {
        _partition.Assign(Offset.Unset);

        _partition.TrackEnd(15);

        _partition.Position.Tracker.ShouldNotBeNull().StartOffset.ShouldBe(Offset.End);
        _partition.Position.IsUnknown.ShouldBeTrue();
    }

    private static ConsumeResult<byte[]?, byte[]?> CreateRecord(long offset) =>
        new() { TopicPartitionOffset = new TopicPartitionOffset(Partition, offset) };

    private static ConsumeResult<byte[]?, byte[]?> CreateEnd(long offset) =>
        new() { TopicPartitionOffset = new TopicPartitionOffset(Partition, offset), IsPartitionEOF = true };

    private void StartCatchUp(string catchUp)
    {
        if (catchUp == "none")
            return;

        _partition.StartCatchUp();

        if (catchUp != "pending")
            _partition.CatchUp!.MarkCaughtUp();

        if (catchUp == "replayed")
            _partition.CatchUp!.TryStopAtEnd();
    }

    private void PollUntilEnd(params string[] records)
    {
        for (int i = 0; i < records.Length; i++)
        {
            _partition.Position.Track(i);

            switch (records[i])
            {
                case "processing":
                    AddToLedger(new KafkaOffset(Partition, i), false);
                    break;
                case "waiting":
                    AddToLedger(new KafkaOffset(Partition, i), true);
                    break;
                case "left out":
                    _partition.Position.Tracker!.LeaveOut([i]);
                    break;
                case "rolled back":
                    _partition.Position.Tracker!.TrackRollback(i);
                    break;
                default:
                    _partition.Position.Tracker!.Resolve(i);
                    break;
            }
        }

        _partition.Position.TrackEnd();
        _partition.CatchUp!.SetEnd(records.Length);
    }

    private void AddToLedger(KafkaOffset offset, bool isWaiting)
    {
        _ledger.Add(new BrokerMessage(offset));

        if (!isWaiting)
            return;

        DeliveryTransaction transaction = new();
        _ledger.Join(offset, transaction);
        _ledger.ExpectInput(transaction);
    }

    private PartitionPosition AssignAndSeek()
    {
        _partition.Assign(10);
        _partition.Position.Track(10);
        _partition.Position.Seek(5);

        return _partition.Position;
    }
}
