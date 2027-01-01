// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class CatchUpTrackerTests
{
    private static readonly TopicPartition Partition0 = new("topic", 0);

    private static readonly TopicPartition Partition1 = new("topic", 1);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(CatchUpMode.None, false)]
    [InlineData(CatchUpMode.KeepConsuming, true)]
    [InlineData(CatchUpMode.Disconnect, true)]
    public void IsEnabled_ShouldReflectMode(CatchUpMode mode, bool expected)
    {
        CatchUpTracker tracker = new(mode, false);

        tracker.Mode.ShouldBe(mode);
        tracker.IsEnabled.ShouldBe(expected);
    }

    [Fact]
    public void Methods_ShouldReturnNeutralResults_WhenDisabled()
    {
        CatchUpTracker tracker = new(CatchUpMode.None, true);

        tracker.Reset();
        tracker.OnRecordPolled(new TopicPartitionOffset(Partition0, 1));

        tracker.IsCurrent(0).ShouldBeTrue();
        tracker.IsTracking.ShouldBeFalse();
        tracker.StartReading([Partition0]);
        tracker.AddPartitions([Partition0]);
        tracker.RetainPartitions([]);
        tracker.GetRemainingEnds().ShouldBeNull();
        tracker.GetLastPolledOffset(Partition0).ShouldBeNull();
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 2));
        tracker.GetEnd(Partition0).ShouldBeNull();
        tracker.GetRemainingEnd(Partition0).ShouldBeNull();
        tracker.ForgetEnd(Partition0);
        tracker.MarkCaughtUp(Partition0);
        tracker.OnSought(new TopicPartitionOffset(Partition0, 0));
        tracker.OnResumed(Partition0);
        tracker.MustPauseAtEnd(Partition0).ShouldBeFalse();
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
        tracker.WaitUntilCaughtUpAsync(CancellationToken.None).IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public void StartReading_ShouldIgnorePartitions_WhenAlreadyCaughtUp()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, true);
        tracker.StartReading([]);
        tracker.Complete();

        tracker.StartReading([Partition0]);

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
        tracker.GetRemainingEnds().ShouldBeNull();
    }

    [Fact]
    public void StartReading_ShouldKeepPartitionState_WhenPartitionAddedAgain()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0, Partition1]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));

        tracker.StartReading([Partition0]);

        tracker.GetEnd(Partition0).ShouldBe(new Offset(4));
    }

    [Fact]
    public void AddPartitions_ShouldRequireNewPartitionToBeCaughtUp()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);
        tracker.MarkCaughtUp(Partition0);

        tracker.AddPartitions([Partition1]);

        tracker.GetRemainingEnds().ShouldBeNull();
        tracker.IsPartitionCaughtUp(Partition1).ShouldBeFalse();
    }

    [Fact]
    public void AddPartitions_ShouldIgnorePartitions_WhenAlreadyCaughtUp()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, true);
        tracker.StartReading([]);
        tracker.Complete();

        tracker.AddPartitions([Partition0]);

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
    }

    [Fact]
    public void Suspend_ShouldPreventConsumerFromCatchingUpUntilNextStart()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0, Partition1]);

        tracker.Suspend();
        tracker.RetainPartitions([Partition0]);
        tracker.AddPartitions([]);
        tracker.MarkCaughtUp(Partition0);

        tracker.GetRemainingEnds().ShouldBeNull();

        tracker.StartReading([Partition0]);

        tracker.GetRemainingEnds().ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public void RetainPartitions_ShouldIgnoreReleasedPartitions()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0, Partition1]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 5));

        tracker.RetainPartitions([Partition0]);

        tracker.GetRemainingEnds().ShouldBe([new TopicPartitionOffset(Partition0, 5)]);
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();
        tracker.IsPartitionCaughtUp(Partition1).ShouldBeTrue();
    }

    // A partition being replayed might be assigned again before the disconnection
    [Fact]
    public void RetainPartitions_ShouldKeepReleasedPartitions_WhenConsumerIsCaughtUpAndMustBeDisconnected()
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0, Partition1]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.SetEnd(new TopicPartitionOffset(Partition1, 4));
        tracker.Complete();
        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();

        tracker.RetainPartitions([Partition1]);
        tracker.AddPartitions([Partition0]);

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();
        tracker.GetRemainingEnd(Partition0).ShouldBe(new Offset(4));
        tracker.IsPartitionCaughtUp(Partition1).ShouldBeTrue();
        tracker.GetRemainingEnds().ShouldBeNull();
    }

    [Fact]
    public void GetLastPolledOffset_ShouldReturnHighestOffset()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);

        tracker.GetLastPolledOffset(Partition0).ShouldBeNull();

        tracker.OnRecordPolled(new TopicPartitionOffset(Partition0, 3));
        tracker.OnRecordPolled(new TopicPartitionOffset(Partition0, 7));
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 8));
        tracker.OnRecordPolled(new TopicPartitionOffset(Partition0, 5));

        tracker.GetLastPolledOffset(Partition0).ShouldBe(7);
    }

    [Fact]
    public void GetEnd_ShouldReturnFirstEnd()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);

        tracker.GetEnd(Partition0).ShouldBeNull();

        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 6));

        tracker.GetEnd(Partition0).ShouldBe(new Offset(4));
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Partition_ShouldBeIgnored_WhenNotTrackedOrConsumerIsCaughtUp(bool isConsumerCaughtUp)
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading(isConsumerCaughtUp ? [Partition0] : [Partition1]);

        if (isConsumerCaughtUp)
            tracker.Complete();

        tracker.OnRecordPolled(new TopicPartitionOffset(Partition0, 4));
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 5));
        tracker.OnSought(new TopicPartitionOffset(Partition0, 0));
        tracker.OnResumed(Partition0);

        tracker.MustPauseAtEnd(Partition0).ShouldBeFalse();
        tracker.GetLastPolledOffset(Partition0).ShouldBeNull();
        tracker.GetEnd(Partition0).ShouldBeNull();
        tracker.GetRemainingEnd(Partition0).ShouldBeNull();
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
    }

    [Fact]
    public void Partition_ShouldStillBeTracked_WhenConsumerIsCaughtUpAndMustBeDisconnected()
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.Complete();

        tracker.GetEnd(Partition0).ShouldBe(new Offset(4));
        tracker.MustPauseAtEnd(Partition1).ShouldBeFalse();
        tracker.GetRemainingEnd(Partition0).ShouldBeNull();
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();

        // Consumed again, up to its end
        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();

        tracker.GetRemainingEnd(Partition0).ShouldBe(new Offset(4));
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();
        tracker.GetRemainingEnds().ShouldBeNull();

        tracker.MarkCaughtUp(Partition0);

        tracker.GetRemainingEnd(Partition0).ShouldBeNull();
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();

        tracker.OnResumed(Partition0);

        tracker.MustPauseAtEnd(Partition0).ShouldBeFalse();

        tracker.OnSought(new TopicPartitionOffset(Partition0, 0));

        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();
    }

    // Partition 0 ends with records that are waiting for other ones, while partition 1 is being consumed again
    [Fact]
    public void Complete_ShouldMarkPartitionsAsCaughtUp_UnlessTheyAreReplayed()
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0, Partition1]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.SetEnd(new TopicPartitionOffset(Partition1, 4));
        tracker.MarkCaughtUp(Partition1);
        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();
        tracker.MustPauseAtEnd(Partition1).ShouldBeTrue();
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();

        tracker.Complete();

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
        tracker.IsPartitionCaughtUp(Partition1).ShouldBeFalse();
    }

    // It can be replayed, or its offsets can start over
    [Fact]
    public void MarkCaughtUp_ShouldKeepTrackingPartition()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));

        tracker.GetRemainingEnd(Partition0).ShouldBe(new Offset(4));

        tracker.MarkCaughtUp(Partition0);
        tracker.OnRecordPolled(new TopicPartitionOffset(Partition0, 4));

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
        tracker.GetRemainingEnd(Partition0).ShouldBeNull();
        tracker.GetEnd(Partition0).ShouldBe(new Offset(4));
        tracker.GetLastPolledOffset(Partition0).ShouldBe(4);

        tracker.ForgetEnd(Partition0);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 1));

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
        tracker.GetEnd(Partition0).ShouldBe(new Offset(1));
    }

    [Fact]
    public void MustPauseAtEnd_ShouldRequirePartitionToBeCaughtUpAgain_ButNotForConsumer()
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.MarkCaughtUp(Partition0);

        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();
        tracker.GetRemainingEnd(Partition0).ShouldBe(new Offset(4));
        tracker.GetRemainingEnds().ShouldNotBeNull().ShouldBeEmpty();

        tracker.MarkCaughtUp(Partition0);

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
        tracker.GetRemainingEnd(Partition0).ShouldBeNull();
    }

    // The pause might have been lifted, but not by the user
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MustPauseAtEnd_ShouldReturnTrue_UntilResumedAtEnd(bool isEndReachedAgain)
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0]);
        tracker.OnResumed(Partition0);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.OnResumed(Partition0);
        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();

        if (isEndReachedAgain)
            tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();

        tracker.OnResumed(Partition0);

        tracker.MustPauseAtEnd(Partition0).ShouldBeFalse();
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(-1, false)] // End
    [InlineData(-2, false)] // Beginning
    [InlineData(-2001, false)]
    public void MustPauseAtEnd_ShouldReturnTrueAgain_WhenResumedPartitionIsSoughtBack(long offset, bool expected)
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.MustPauseAtEnd(Partition0);
        tracker.OnResumed(Partition0);

        tracker.OnSought(new TopicPartitionOffset(Partition0, offset));

        tracker.MustPauseAtEnd(Partition0).ShouldBe(expected);
    }

    // Resuming the partition while it's read up to its end doesn't let it be consumed past it. While the client looks up the offset, nothing
    // tells yet whether it precedes the end.
    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(-1, false)] // End
    [InlineData(-2, false)] // Beginning
    public void OnResumed_ShouldLetPartitionBeConsumedPastEnd_UnlessSoughtBack(long offset, bool expected)
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.OnSought(new TopicPartitionOffset(Partition0, 0));
        tracker.OnSought(new TopicPartitionOffset(Partition0, offset));

        tracker.OnResumed(Partition0);

        tracker.MustPauseAtEnd(Partition0).ShouldBe(expected);
    }

    [Fact]
    public void MustPauseAtEnd_ShouldReturnTrue_WhenPartitionIsSoughtAndResumedBeforeEndIsKnown()
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0]);
        tracker.OnSought(new TopicPartitionOffset(Partition0, Offset.End));
        tracker.OnResumed(Partition0);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));

        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();
    }

    [Fact]
    public void ForgetEnd_ShouldRequireResumedPartitionToBePausedAtNewEnd()
    {
        CatchUpTracker tracker = new(CatchUpMode.Disconnect, false);
        tracker.StartReading([Partition0]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 4));
        tracker.MustPauseAtEnd(Partition0);
        tracker.OnResumed(Partition0);

        tracker.ForgetEnd(Partition0);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 1));

        tracker.MustPauseAtEnd(Partition0).ShouldBeTrue();
    }

    [Fact]
    public void ForgetEnd_ShouldLetNewEndBeSet()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);
        tracker.OnRecordPolled(new TopicPartitionOffset(Partition0, 9));
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 10));

        tracker.ForgetEnd(Partition0);

        tracker.GetEnd(Partition0).ShouldBeNull();
        tracker.GetLastPolledOffset(Partition0).ShouldBeNull();

        tracker.SetEnd(new TopicPartitionOffset(Partition0, 2));

        tracker.GetEnd(Partition0).ShouldBe(new Offset(2));
    }

    [Fact]
    public void GetRemainingEnds_ShouldReturnPartitionsNotCaughtUp_OnceAllEndsAreReached()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0, Partition1]);
        tracker.SetEnd(new TopicPartitionOffset(Partition0, 5));

        tracker.GetRemainingEnds().ShouldBeNull();

        tracker.SetEnd(new TopicPartitionOffset(Partition1, 3));

        tracker.GetRemainingEnds().ShouldBe([new TopicPartitionOffset(Partition0, 5), new TopicPartitionOffset(Partition1, 3)]);

        tracker.MarkCaughtUp(Partition0);

        tracker.GetRemainingEnds().ShouldBe([new TopicPartitionOffset(Partition1, 3)]);

        tracker.MarkCaughtUp(Partition1);

        tracker.GetRemainingEnds().ShouldNotBeNull().ShouldBeEmpty();

        tracker.Complete();

        tracker.GetRemainingEnds().ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetRemainingEnds_ShouldReturnNull_WhenDynamicAssignmentIsEmpty(bool isStaticAssignment)
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, isStaticAssignment);

        tracker.GetRemainingEnds().ShouldBeNull();

        tracker.StartReading([]);

        tracker.GetRemainingEnds().ShouldBe(isStaticAssignment ? [] : null);
    }

    [Theory]
    [InlineData(CatchUpMode.KeepConsuming, false)]
    [InlineData(CatchUpMode.Disconnect, true)]
    public void IsTracking_ShouldReturnTrue_UntilPartitionsAreNotNeededAnymore(CatchUpMode mode, bool expectedOnceCaughtUp)
    {
        CatchUpTracker tracker = new(mode, false);
        tracker.IsTracking.ShouldBeFalse();
        tracker.StartReading([Partition0]);
        tracker.MarkCaughtUp(Partition0);

        tracker.IsTracking.ShouldBeTrue();

        tracker.Complete();

        tracker.IsTracking.ShouldBe(expectedOnceCaughtUp);

        tracker.Reset();

        tracker.IsTracking.ShouldBeFalse();
    }

    [Fact]
    public void IsPartitionCaughtUp_ShouldReturnTrue_WhenPartitionNotTracked()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);

        tracker.IsPartitionCaughtUp(Partition1).ShouldBeTrue();
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();
    }

    [Fact]
    public void Reset_ShouldIncrementGeneration()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, true);
        tracker.IsCurrent(0).ShouldBeTrue();

        tracker.Reset();

        tracker.IsCurrent(0).ShouldBeFalse();
        tracker.IsCurrent(1).ShouldBeTrue();
        tracker.StartReading([]);
        tracker.Complete().Generation.ShouldBe(1);
    }

    [Fact]
    public void Reset_ShouldClearPartitionsAndAssignment()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, true);
        tracker.StartReading([Partition0]);

        tracker.Reset();

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();
        tracker.GetRemainingEnds().ShouldBeNull();
    }

    [Fact]
    public async Task Reset_ShouldKeepPendingWaiters_WhenNotCaughtUp()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);
        Task waitTask = tracker.WaitUntilCaughtUpAsync(CancellationToken.None);

        tracker.Reset();
        tracker.StartReading([Partition0]);
        CatchUpTracker.CaughtUpNotification notification = tracker.Complete();

        waitTask.IsCompleted.ShouldBeFalse();
        notification.TaskCompletionSource.SetResult();
        await waitTask.WaitAsync(Timeout);
        waitTask.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task Reset_ShouldStartNewCatchUp_WhenCaughtUp()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        tracker.StartReading([Partition0]);
        CatchUpTracker.CaughtUpNotification firstNotification = tracker.Complete();
        firstNotification.TaskCompletionSource.SetResult();
        await tracker.WaitUntilCaughtUpAsync(CancellationToken.None).WaitAsync(Timeout);

        tracker.Reset();

        Task waitTask = tracker.WaitUntilCaughtUpAsync(CancellationToken.None);

        waitTask.IsCompleted.ShouldBeFalse();
        tracker.IsPartitionCaughtUp(Partition0).ShouldBeTrue();

        tracker.StartReading([Partition0]);

        tracker.IsPartitionCaughtUp(Partition0).ShouldBeFalse();

        CatchUpTracker.CaughtUpNotification secondNotification = tracker.Complete();

        secondNotification.Generation.ShouldBe(1);
        secondNotification.TaskCompletionSource.ShouldNotBeSameAs(firstNotification.TaskCompletionSource);

        secondNotification.TaskCompletionSource.SetResult();
        await waitTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task WaitUntilCaughtUpAsync_ShouldBeCanceled_WhenTokenCanceled()
    {
        CatchUpTracker tracker = new(CatchUpMode.KeepConsuming, false);
        using CancellationTokenSource cancellationTokenSource = new();
        Task waitTask = tracker.WaitUntilCaughtUpAsync(cancellationTokenSource.Token);

        await cancellationTokenSource.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => waitTask.WaitAsync(Timeout));
    }
}
