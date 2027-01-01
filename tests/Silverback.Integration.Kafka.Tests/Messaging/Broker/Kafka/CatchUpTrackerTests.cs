// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class CatchUpTrackerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly PartitionStates _partitions = new(new KafkaConsumerConfiguration());

    private readonly DeliveryLedger _ledger = new();

    private readonly PartitionState _partition0;

    private readonly PartitionState _partition1;

    public CatchUpTrackerTests()
    {
        _partition0 = _partitions.GetOrAdd(new TopicPartition("topic", 0));
        _partition1 = _partitions.GetOrAdd(new TopicPartition("topic", 1));
    }

    [Theory]
    [InlineData(CatchUpMode.None, false)]
    [InlineData(CatchUpMode.KeepConsuming, true)]
    [InlineData(CatchUpMode.Disconnect, true)]
    public void IsEnabled_ShouldReflectMode(CatchUpMode mode, bool expected)
    {
        CatchUpTracker tracker = CreateTracker(mode);

        tracker.Mode.ShouldBe(mode);
        tracker.IsEnabled.ShouldBe(expected);
    }

    [Fact]
    public void Methods_ShouldHaveNoEffect_WhenDisabled()
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.None, true);
        _partition0.Assign(0);

        tracker.StartReading();
        tracker.AddPartitions([_partition0]);

        tracker.IsTracking.ShouldBeFalse();
        tracker.Check([_partition0]).ShouldBeNull();
        _partition0.CatchUp.ShouldBeNull();
        tracker.WaitUntilCaughtUpAsync(CancellationToken.None).IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public void StartReading_ShouldAddAssignedPartitions()
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.KeepConsuming);
        _partition0.Assign(0);

        tracker.StartReading();

        _partition0.CatchUp.ShouldNotBeNull();
        _partition1.CatchUp.ShouldBeNull();
    }

    [Fact]
    public void StartReading_ShouldKeepCatchUp_WhenPartitionIsAddedAgain()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.KeepConsuming, _partition0, _partition1);
        PartitionCatchUp? catchUp = _partition0.CatchUp;

        tracker.StartReading();

        _partition0.CatchUp.ShouldNotBeNull().ShouldBeSameAs(catchUp);
    }

    [Fact]
    public void StartReadingAndAddPartitions_ShouldIgnorePartitions_WhenConsumerIsCaughtUp()
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.KeepConsuming, true);
        tracker.StartReading();
        tracker.Check([]).ShouldNotBeNull();
        _partition0.Assign(0);

        tracker.StartReading();
        tracker.AddPartitions([_partition0]);

        _partition0.CatchUp.ShouldBeNull();
        tracker.Check([_partition0]).ShouldBeNull();
    }

    [Fact]
    public void AddPartitions_ShouldRequireNewPartitionToBeCaughtUp()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.KeepConsuming, _partition0);
        ReachEnd(_partition0);

        tracker.AddPartitions([_partition1]);

        tracker.Check([_partition0]).ShouldBeNull();
        _partition0.CatchUp!.IsCaughtUp.ShouldBeTrue();
        _partition1.CatchUp!.IsCaughtUp.ShouldBeFalse();
    }

    [Fact]
    public void OnPartitionsReleased_ShouldRemovePartitionsNotAssignedAnymore()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.KeepConsuming, _partition0, _partition1);
        ReachEnd(_partition0);
        _partition1.Lose();

        tracker.OnPartitionsReleased(true);

        _partition0.CatchUp.ShouldNotBeNull();
        _partition1.CatchUp.ShouldBeNull();
        tracker.Check([]).ShouldNotBeNull();
    }

    [Fact]
    public void OnPartitionsReleased_ShouldPreventConsumerFromCatchingUpUntilNextStart_WhenConsumerIsNotReading()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.KeepConsuming, _partition0, _partition1);
        ReachEnd(_partition0);
        _partition1.Lose();

        tracker.OnPartitionsReleased(false);
        tracker.AddPartitions([]);
        tracker.OnPartitionsReleased(true);

        tracker.Check([_partition0]).ShouldBeNull();

        tracker.StartReading();

        tracker.Check([]).ShouldNotBeNull();
    }

    // A partition being replayed might be assigned again before the disconnection
    [Fact]
    public void OnPartitionsReleased_ShouldKeepPartitions_WhenConsumerIsCaughtUpAndMustBeDisconnected()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.Disconnect, _partition0);
        ReachEnd(_partition0);
        tracker.Check([_partition0]).ShouldNotBeNull();
        _partition0.CatchUp!.TryStopAtEnd().ShouldBeTrue();
        _partition0.Lose();

        tracker.OnPartitionsReleased(true);

        _partition0.CatchUp.ShouldNotBeNull().MustBeConsumed.ShouldBeTrue();
    }

    [Fact]
    public void Check_ShouldReturnNotificationOnce_WhenEveryPartitionIsCaughtUp()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.KeepConsuming, _partition0, _partition1);

        tracker.Check([_partition0, _partition1]).ShouldBeNull();

        ReachEnd(_partition0);

        tracker.Check([_partition0, _partition1]).ShouldBeNull();
        _partition0.CatchUp!.IsCaughtUp.ShouldBeTrue();

        ReachEnd(_partition1);

        tracker.Check([_partition1]).ShouldNotBeNull();
        tracker.Check([_partition0, _partition1]).ShouldBeNull();
    }

    [Fact]
    public void Check_ShouldReturnNotification_WhenCaughtUpPartitionIsConsumedAgain()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.KeepConsuming, _partition0, _partition1);
        ReachEnd(_partition0);
        tracker.Check([_partition0]).ShouldBeNull();
        _partition0.CatchUp!.ForgetEnd();
        tracker.GetProgress(_partition0).ShouldBe(CatchUpProgress.Pending);

        ReachEnd(_partition1);

        tracker.Check([_partition1]).ShouldNotBeNull();
    }

    // It's enough for the consumer, but the record can still be processed or rolled back
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming)]
    [InlineData(CatchUpMode.Disconnect)]
    public void Check_ShouldNotMarkPartitionWithWaitingRecord_UntilConsumerIsCaughtUp(CatchUpMode mode)
    {
        CatchUpTracker tracker = StartReading(mode, _partition0, _partition1);
        PollWaitingRecord(_partition0);

        tracker.Check([_partition0]).ShouldBeNull();
        _partition0.CatchUp!.IsCaughtUp.ShouldBeFalse();

        ReachEnd(_partition1);

        tracker.Check([_partition0, _partition1]).ShouldNotBeNull();
        (_partition0.CatchUp?.IsCaughtUp).ShouldBe(mode == CatchUpMode.Disconnect ? true : null);
    }

    // Partition 0 ends with a record that is waiting for other ones, while partition 1 is being consumed again
    [Fact]
    public void Check_ShouldMarkPartitionsAsCaughtUp_UnlessTheyAreReplayed()
    {
        CatchUpTracker tracker = StartReading(CatchUpMode.Disconnect, _partition0, _partition1);
        PollWaitingRecord(_partition0);
        ReachEnd(_partition1);
        _partition1.CatchUp!.MarkCaughtUp();
        _partition0.CatchUp!.TryStopAtEnd().ShouldBeTrue();
        _partition1.CatchUp.TryStopAtEnd().ShouldBeTrue();

        tracker.Check([]).ShouldNotBeNull();

        _partition0.CatchUp.MustBeConsumed.ShouldBeFalse();
        _partition1.CatchUp.MustBeConsumed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Check_ShouldReturnNotification_WhenAssignmentIsEmptyOnlyIfStatic(bool isStaticAssignment)
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.KeepConsuming, isStaticAssignment);

        tracker.Check([]).ShouldBeNull();

        tracker.StartReading();

        (tracker.Check([]) != null).ShouldBe(isStaticAssignment);
    }

    [Theory]
    [InlineData(CatchUpMode.KeepConsuming, false)]
    [InlineData(CatchUpMode.Disconnect, true)]
    public void IsTracking_ShouldReturnTrue_UntilPartitionsAreNotNeededAnymore(CatchUpMode mode, bool expectedOnceCaughtUp)
    {
        CatchUpTracker tracker = StartReading(mode, _partition0);
        tracker.IsTracking.ShouldBeTrue();
        ReachEnd(_partition0);

        tracker.Check([_partition0]).ShouldNotBeNull();

        tracker.IsTracking.ShouldBe(expectedOnceCaughtUp);

        tracker.Reset();

        tracker.IsTracking.ShouldBeTrue();
    }

    [Fact]
    public void GetProgress_ShouldUseLedgerOfPartition()
    {
        TopicPartition? requestedPartition = null;
        CatchUpTracker tracker = new(
            CatchUpMode.KeepConsuming,
            false,
            _partitions,
            topicPartition =>
            {
                requestedPartition = topicPartition;
                return _ledger;
            });
        _partition1.Assign(0);
        tracker.StartReading();
        PollWaitingRecord(_partition1);

        tracker.GetProgress(_partition1).ShouldBe(CatchUpProgress.Waiting);

        requestedPartition.ShouldBe(_partition1.TopicPartition);
    }

    [Fact]
    public void Reset_ShouldIncrementGenerationAndRequireNextStart()
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.KeepConsuming, true);
        tracker.StartReading();
        tracker.IsCurrent(0).ShouldBeTrue();

        tracker.Reset();

        tracker.IsCurrent(0).ShouldBeFalse();
        tracker.IsCurrent(1).ShouldBeTrue();
        tracker.Check([]).ShouldBeNull();

        tracker.StartReading();

        tracker.Check([]).ShouldNotBeNull().Generation.ShouldBe(1);
    }

    [Fact]
    public async Task Reset_ShouldKeepPendingWaiters_WhenNotCaughtUp()
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.KeepConsuming, true);
        tracker.StartReading();
        Task waitTask = tracker.WaitUntilCaughtUpAsync(CancellationToken.None);

        tracker.Reset();
        tracker.StartReading();
        CatchUpTracker.CaughtUpNotification notification = tracker.Check([]).ShouldNotBeNull();

        waitTask.IsCompleted.ShouldBeFalse();
        notification.TaskCompletionSource.SetResult();
        await waitTask.WaitAsync(Timeout);
        waitTask.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task Reset_ShouldStartNewCatchUp_WhenCaughtUp()
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.KeepConsuming, true);
        tracker.StartReading();
        CatchUpTracker.CaughtUpNotification firstNotification = tracker.Check([]).ShouldNotBeNull();
        firstNotification.TaskCompletionSource.SetResult();
        await tracker.WaitUntilCaughtUpAsync(CancellationToken.None).WaitAsync(Timeout);

        tracker.Reset();

        Task waitTask = tracker.WaitUntilCaughtUpAsync(CancellationToken.None);

        waitTask.IsCompleted.ShouldBeFalse();

        tracker.StartReading();
        CatchUpTracker.CaughtUpNotification secondNotification = tracker.Check([]).ShouldNotBeNull();

        secondNotification.Generation.ShouldBe(1);
        secondNotification.TaskCompletionSource.ShouldNotBeSameAs(firstNotification.TaskCompletionSource);

        secondNotification.TaskCompletionSource.SetResult();
        await waitTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task WaitUntilCaughtUpAsync_ShouldBeCanceled_WhenTokenCanceled()
    {
        CatchUpTracker tracker = CreateTracker(CatchUpMode.KeepConsuming);
        using CancellationTokenSource cancellationTokenSource = new();
        Task waitTask = tracker.WaitUntilCaughtUpAsync(cancellationTokenSource.Token);

        await cancellationTokenSource.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => waitTask.WaitAsync(Timeout));
    }

    private static void ReachEnd(PartitionState partition)
    {
        partition.Position.TrackEnd();
        partition.CatchUp!.SetEnd(0);
    }

    private CatchUpTracker CreateTracker(CatchUpMode mode, bool isStaticAssignment = false) =>
        new(mode, isStaticAssignment, _partitions, _ => _ledger);

    private CatchUpTracker StartReading(CatchUpMode mode, params PartitionState[] partitions)
    {
        CatchUpTracker tracker = CreateTracker(mode);

        foreach (PartitionState partition in partitions)
        {
            partition.Assign(0);
        }

        tracker.StartReading();

        return tracker;
    }

    private void PollWaitingRecord(PartitionState partition)
    {
        KafkaOffset offset = new(partition.TopicPartition, 0);
        DeliveryTransaction transaction = new();
        _ledger.Add(new BrokerMessage(offset));
        _ledger.Join(offset, transaction);
        _ledger.ExpectInput(transaction);
        partition.Position.Track(0);
        partition.Position.TrackEnd();
        partition.CatchUp!.SetEnd(1);
    }
}
