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

    private readonly PartitionState _partition = new(Partition);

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

    [Fact]
    public void OnChannelStarting_ShouldReplacePosition_WhenSought()
    {
        PartitionPosition previousPosition = AssignAndSeek();

        _partition.OnChannelStarting(_partition.ChannelStartOffset);

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker.ShouldNotBeNull().RestartOffset.ShouldBe(new Offset(5));
        _partition.Position.SoughtOffset.ShouldBeNull();
        _partition.Position.Replacement.ShouldNotBeNull();
        _partition.RestartOffset.ShouldBe(new Offset(5));
    }

    [Fact]
    public void StartOver_ShouldReplacePosition()
    {
        _partition.Assign(10);
        PartitionPosition previousPosition = _partition.Position;

        _partition.StartOver(3);

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker.ShouldNotBeNull().StartOffset.ShouldBe(new Offset(3));
        _partition.Position.Replacement.ShouldNotBeNull();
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
    [InlineData("sought", null, 5L)]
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

        if (state.StartsWith("sought", StringComparison.Ordinal))
            _partition.MoveTo(state.Contains("special", StringComparison.Ordinal) ? Offset.Beginning : 5);

        (_partition.UnreadStartOffset?.Value).ShouldBe(expectedUnreadStartOffset);
        (_partition.ChannelStartOffset?.Value).ShouldBe(expectedChannelStartOffset);
    }

    // The offsets -1 and -2 are the end and the beginning of the partition
    [Theory]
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
    }

    [Fact]
    public void Hold_ShouldReplaceHeldResult()
    {
        ConsumeResult<byte[]?, byte[]?> newerEndOfPartition = new() { IsPartitionEOF = true };
        _partition.Hold(EndOfPartition, 1);

        _partition.Hold(newerEndOfPartition, 2);

        _partition.HeldResult.ShouldBe(newerEndOfPartition);
        _partition.HeldAtPoll.ShouldBe(2);

        _partition.ForgetHeldResult();

        _partition.HeldResult.ShouldBeNull();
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
        _partition.HeldAtPoll.ShouldBe(3);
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
    [InlineData(5, true)]
    [InlineData(10, false)]
    public void MoveTo_ShouldRequirePartitionToStopAtEndAgain_WhenSoughtBack(long offset, bool expected)
    {
        _partition.Assign(0);
        _partition.StartCatchUp();
        _partition.CatchUp!.SetEnd(10);
        _partition.CatchUp.TryStopAtEnd();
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
    [InlineData("begin revocation", true)]
    [InlineData("end revocation", false)]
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
            case "end revocation":
                _partition.BeginRevocation();
                _partition.EndRevocation();
                break;
            default:
                _partition.Lose();
                break;
        }

        (_partition.RestartOffset != null).ShouldBe(keepsRestartOffset);
        _partition.HeldResult.ShouldBeNull();
    }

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
