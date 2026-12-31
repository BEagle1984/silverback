// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OnPartitionsLost_ShouldReturnAndRefuseLateCommit_WhenStillProcessing(bool isIndependent, bool useClientSideOffsetStore)
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, useClientSideOffsetStore) with { ProcessPartitionsIndependently = isIndependent });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        ChannelIncarnation incarnation = harness.GetChannel(0).Incarnation.ShouldNotBeNull();
        bool? isEndingOnceDelaysAreCanceled = null;
        incarnation.DelaysCancellationToken.Register(() => isEndingOnceDelaysAreCanceled = incarnation.IsEnding);
        harness.Client.ClearReceivedCalls();

        // The poll completes while the subscriber is still running
        await LoseAsync(harness, 0, 1);

        // The reading was already canceled when a pending retry delay is interrupted, or another message could be processed
        isEndingOnceDelaysAreCanceled.ShouldBe(true);
        incarnation.IsEnding.ShouldBeTrue();
        incarnation.IsPartitionTakenAway.ShouldBeTrue();
        incarnation.Dead.IsCompleted.ShouldBeFalse();
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
        GetStorableOffsets(harness.Consumer, harness.Contexts.Single(), true).ShouldBeEmpty();

        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1 && harness.Channels.GetRegisteredChannels().Count == 0);

        harness.Stored.ShouldBeEmpty();
        harness.Commits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    // The client doesn't list the partitions that a callback added to the assignment
    [Fact]
    public async Task OnPartitionsLost_ShouldLoseWholeAssignment_WhenRebalanceIsEager()
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, true) with { PartitionAssignmentStrategy = PartitionAssignmentStrategy.Range });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 9);
        await harness.DeliverAsync((9, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);

        await LoseAsync(harness, 0);
        await harness.Consumer.CommitAsync(harness.Handled.Single());
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);

        harness.Stored.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnPartitionsLost_ShouldReadPartitionAgainOnceProcessingIsCompleted_WhenAssignedAgainWithoutOffsetStore(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = isIndependent });
        Gate gate = await LoseWhileProcessingAsync(harness);
        PartitionChannel lostChannel = harness.GetChannel(0);

        await AssignAsync(harness, ToOffset(0, 0));

        harness.GetChannel(0).ShouldBeSameAs(lostChannel);

        // The late commit is refused, even if the partition is assigned
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        harness.Stored.ShouldBeEmpty();

        await WaitUntilStartedAgainAsync(harness);
        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0, 0, 1]);
        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 2)]);
        await harness.Client.DidNotReceive().ReconnectAsync();
        harness.Errors.ShouldBeEmpty();
    }

    // The rolled back offset belongs to the lost assignment
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnPartitionsLost_ShouldIgnoreRollbacksOfLostProcessing_WhenAssignedAgain(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = isIndependent });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        KafkaOffset lostOffset = harness.Handled.Single();
        await harness.Consumer.RollbackAsync(lostOffset);

        await LoseAsync(harness, 0);
        await AssignAsync(harness, ToOffset(0, 40));
        await harness.Consumer.RollbackAsync(lostOffset);
        await harness.DeliverAsync((0, 40));
        gate.Release.TrySetResult(true);
        await WaitUntilStartedAgainAsync(harness);

        // Late again, when the next channel is live
        PartitionChannel channel = harness.GetChannel(0);
        await harness.Consumer.RollbackAsync(lostOffset);

        channel.IsEnding.ShouldBeFalse();
        harness.Seeks.ShouldBe([ToOffset(0, 40)]);
        harness.Paused.ShouldBeEmpty();
    }

    // The lost processing can still complete a store that began before the loss
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnPartitionsLost_ShouldReconnectOnceProcessingIsCompleted_WhenAssignedAgainWithOffsetStore(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, true) with { ProcessPartitionsIndependently = isIndependent });
        Gate gate = await LoseWhileProcessingAsync(harness);
        PartitionChannel lostChannel = harness.GetChannel(0);
        TopicPartitionOffset[] assignedOffsets = [new("topic", 0, Offset.Unset), new("topic", 1, Offset.Unset)];
        IReadOnlyCollection<TopicPartitionOffset> returnedOffsets = [];
        int readsCount = 0;
        harness.BeforeGetStore = () => Interlocked.Increment(ref readsCount);

        await harness.PollAsync(() =>
        {
            returnedOffsets = harness.Consumer.OnPartitionsAssigned(assignedOffsets);

            return null;
        });

        // The store isn't read, since that could wait for the transaction of the subscriber
        readsCount.ShouldBe(0);
        returnedOffsets.ShouldBe(assignedOffsets);
        harness.Channels.GetRegisteredChannels().ShouldBe([lostChannel]);
        harness.Consumer.StatusInfo.Status.ShouldNotBe(ConsumerStatus.Connected);

        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        CountReconnects(harness).ShouldBe(0);
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        // The next assignment reads the store
        harness.SetStoredOffsets(new KafkaOffset("topic", 0, 4));
        await ReconnectAsync(harness);
        await AssignAsync(harness, assignedOffsets);
        await harness.DeliverAsync((0, 5));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        readsCount.ShouldBe(1);
        harness.Stored.ShouldBe([ToOffset(0, 6)]);
        CountReconnects(harness).ShouldBe(1);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnPartitionsLost_ShouldNotReconnect_WhenOtherPartitionIsAssigned()
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        Gate gate = await LoseWhileProcessingAsync(harness);
        harness.SetStoredOffsets(new KafkaOffset("topic", 1, 4));

        IReadOnlyCollection<TopicPartitionOffset> returnedOffsets = [];
        await harness.PollAsync(() =>
        {
            returnedOffsets = harness.Consumer.OnPartitionsAssigned([new TopicPartitionOffset("topic", 1, Offset.Unset)]);

            return null;
        });
        await harness.DeliverAsync((1, 5));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        returnedOffsets.ShouldBe([ToOffset(1, 5)]);
        harness.Stored.ShouldBe([ToOffset(1, 6)]);
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);
        CountReconnects(harness).ShouldBe(0);
    }

    [Theory]
    [InlineData(-1001, null, -1001)] // Unset: no committed offset
    [InlineData(-1001, 3, 4)]
    [InlineData(-1001, 10, 11)]
    [InlineData(20, null, 20)]
    [InlineData(20, 10, 20)]
    public async Task OnPartitionsLost_ShouldStartAfterStoredOffset_WhenAssignedAgainAfterProcessing(
        long assignedOffset,
        int? storedOffset,
        long expectedOffset)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync([ToOffset(0, 7)]);
        await harness.DeliverAsync((0, 7));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        await LoseAsync(harness, 0);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);

        if (storedOffset != null)
            harness.SetStoredOffsets(new KafkaOffset("topic", 0, storedOffset.Value));

        harness.Consumer.OnPartitionsAssigned([ToOffset(0, assignedOffset)]).ShouldBe([ToOffset(0, expectedOffset)]);

        harness.GetChannel(0).IsEnding.ShouldBeFalse();
        CountReconnects(harness).ShouldBe(0);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task OnPartitionsLost_ShouldReconnectOrStop_WhenStoreCannotBeReadOnceAssignedAgain(bool isCanceled, bool enableAutoRecovery)
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, true) with { EnableAutoRecovery = enableAutoRecovery });
        await harness.StartAsync(0);
        await LoseAsync(harness, 0);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);
        harness.BeforeGetStore = () => throw (isCanceled ? new OperationCanceledException() : new InvalidOperationException("test"));

        await Should.ThrowAsync<Exception>(() => AssignAsync(harness, new TopicPartitionOffset("topic", 0, Offset.Unset)));
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) + CountDisconnects(harness) > 0);

        CountReconnects(harness).ShouldBe(enableAutoRecovery ? 1 : 0);
        CountDisconnects(harness).ShouldBe(enableAutoRecovery ? 0 : 1);
        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
    }

    [Fact]
    public async Task OnPartitionsLost_ShouldCatchUpWithRemainingPartitions_WhenOnlySomeAreAssignedAgain()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync(0, 1);
        await LoseAsync(harness, 0, 1);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);
        await AssignAsync(harness, ToOffset(0, 0));
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();

        await harness.DeliverAsync((0, 0));
        caughtUp.IsCompleted.ShouldBeFalse();
        await harness.DeliverEndOfPartitionAsync(0, 1);

        await caughtUp.WaitAsync(Timeout);
    }

    // Otherwise the consumer would disconnect, or notify the application, without having read the partition
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming)]
    [InlineData(CatchUpMode.Disconnect)]
    public async Task OnPartitionsLost_ShouldNotCatchUpBeforeReconnecting_WhenAssignedAgainWithOffsetStore(CatchUpMode catchUpMode)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true) with
        {
            CatchUpMode = catchUpMode,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0, 1);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        await LoseAsync(harness, 0);

        // The last end of partition is polled before the loop is stopped by the reconnection
        await harness.PollAsync(() =>
        {
            harness.AssignOffsets([new TopicPartitionOffset("topic", 0, Offset.Unset)]);

            return new ConsumeResult<byte[]?, byte[]?>
            {
                IsPartitionEOF = true,
                TopicPartitionOffset = ToOffset(1, 0)
            };
        });
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        caughtUp.IsCompleted.ShouldBeFalse();
        CountDisconnects(harness).ShouldBe(0);
    }

    // E.g. the ones of a deleted topic. The client doesn't assign the others again.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OnPartitionsLost_ShouldKeepOtherPartitions_WhenOnlySomeAreLostWithCooperativeRebalance(
        bool isIndependent,
        bool useClientSideOffsetStore)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, useClientSideOffsetStore) with
        {
            ProcessPartitionsIndependently = isIndependent,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        IConsumerGroupMetadata metadata = Substitute.For<IConsumerGroupMetadata>();
        harness.Client.GetConsumerGroupMetadata().Returns(metadata);
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        ConsumerPipelineContext context = harness.Contexts.Single();

        await LoseAsync(harness, 0);

        GetStorableOffsets(harness.Consumer, context, true).ShouldBe([harness.Handled.Single()]);
        harness.Consumer.GetTransactionOffsets(context).GroupMetadata.ShouldBeSameAs(metadata);

        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.HandlerCommits.Count == 1 &&
            harness.Channels.GetChannel(LifecycleHarness.ToTopicPartition(1)) is { IsEnding: false });
        await harness.PollAsync(() => null);
        await harness.DeliverAsync((1, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(handled => handled.Offset.Value).ShouldBe([0, 1]);
        harness.Stored.ShouldBe([ToOffset(1, 1), ToOffset(1, 2)]);
        CountReconnects(harness).ShouldBe(0);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnPartitionsLost_ShouldWaitForCommitInProgressAndExcludePartitionFromNextOne()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        TaskCompletionSource<bool> commitStarted = NewSignal();
        TaskCompletionSource<bool> releaseCommit = NewSignal();
        harness.OnCommit = () =>
        {
            commitStarted.TrySetResult(true);
            releaseCommit.Task.WaitAsync(Timeout).GetAwaiter().GetResult();

            return new CommittedOffsets(null, new Error(ErrorCode.Local_TimedOut));
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await commitStarted.Task.WaitAsync(Timeout);
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);
        ChannelIncarnation lostIncarnation = harness.GetChannel(0).Incarnation.ShouldNotBeNull();

        // Waits for the commit in progress already when the partition is lost, so it runs before the lost callback completes
        Task queuedCommit = Task.Run(harness.Consumer.CommitStoredOffsets);
        await Task.Delay(50);

        Task lossTask = LoseAsync(harness, 0);

        // The delays aren't held up by the broker
        await LifecycleHarness.WaitUntilAsync(() => lostIncarnation.DelaysCancellationToken.IsCancellationRequested);
        await Should.ThrowAsync<TimeoutException>(() => lossTask.WaitAsync(TimeSpan.FromMilliseconds(100)));

        harness.OnCommit = null;
        releaseCommit.TrySetResult(true);
        await Task.WhenAll(lossTask, queuedCommit).WaitAsync(Timeout);

        // The commit of the lost partition failed, but isn't repeated
        await harness.ShouldHaveCommittedAsync(2);
        harness.Commits.First().ShouldBe([ToOffset(0, 1)]);
        harness.Commits.Last().ShouldBe([ToOffset(1, 1)]);
    }

    // Its stored offset can't be changed by the processing of the lost partition
    [Fact]
    public async Task OnPartitionsLost_ShouldNotReconnect_WhenOtherPartitionOfSameChannelIsAssigned()
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, true) with { ProcessPartitionsIndependently = false });
        Gate gate = await LoseWhileProcessingAsync(harness);
        PartitionChannel lostChannel = harness.GetChannel(0);
        harness.SetStoredOffsets(new KafkaOffset("topic", 1, 4));

        await AssignAsync(harness, new TopicPartitionOffset("topic", 1, Offset.Unset));
        harness.GetChannel(1).ShouldBeSameAs(lostChannel);

        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Channels.GetChannel(LifecycleHarness.ToTopicPartition(1)) is { IsEnding: false });
        await harness.PollAsync(() => null);
        await harness.DeliverAsync((1, 5));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Stored.ShouldBe([ToOffset(1, 6)]);
        CountReconnects(harness).ShouldBe(0);
    }

    // The request is outdated, the other partition is still assigned, and the next loop didn't read the assignment yet
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task OnPartitionsLost_ShouldNotReportConnected_WhenConsumerIsStartedAgainWhileReconnectionIsRequested()
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true) with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        await LoseAsync(harness, 0);
        ConsumerStatus? status = null;

        harness.OnLog = log =>
        {
            if (!log.StartsWith("Triggering reconnect", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            Task.Run(async () =>
            {
                await harness.Consumer.StopAsync(false);
                await harness.Consumer.StartAsync();
            }).Wait(Timeout).ShouldBeTrue();
        };

        await harness.PollAsync(() =>
        {
            harness.AssignOffsets([new TopicPartitionOffset("topic", 0, Offset.Unset)]);
            status = harness.Consumer.StatusInfo.Status;

            return null;
        });

        status.ShouldBe(ConsumerStatus.Started);
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);
    }

    // The client can lose the partition, get it back and return its first record in a single Consume
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task OnPartitionsLost_ShouldForgetSoughtOffset_WhenAssignedAgainDuringSamePoll()
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Consumer.Seek(ToOffset(0, 5));
            harness.Lose(0);
            harness.AssignOffsets([ToOffset(0, 10)]);

            return CreatePolledResult(0, 10);
        });

        // The channel can't be restarted from the sought offset before the partition is lost
        gate.Release.TrySetResult(true);
        await WaitUntilStartedAgainAsync(harness);

        // Only by the user
        harness.Seeks.Count(offset => offset == ToOffset(0, 5)).ShouldBe(1);
    }

    // The stop supersedes the reconnection, and the consumer is started again with the same connection
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task OnPartitionsLost_ShouldReconnectAtNextStart_WhenAssignedAgainWhileStopping(bool isCompletedBeforeLoopStarts)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        Gate gate = await LoseWhileProcessingAsync(harness);
        Gate polling = new();
        Task poll = harness.PollAsync(() =>
        {
            polling.Started.TrySetResult(true);
            polling.Release.Task.Wait(Timeout).ShouldBeTrue();

            return null;
        });
        await polling.Started.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        harness.AssignOffsets([new TopicPartitionOffset("topic", 0, Offset.Unset)]);
        CountReconnects(harness).ShouldBe(0);

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        if (isCompletedBeforeLoopStarts)
        {
            // The previous loop is still polling: the lost channel must not be replaced in the meantime
            gate.Release.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);
        }

        polling.Release.TrySetResult(true);
        await poll;
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
        harness.Handled.Count.ShouldBe(1);
        harness.Stored.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task ResetAssignment_ShouldAllowReadingNextAssignment_WhenRebalanceCallbackFailed()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await StopAsync(harness);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);
        harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test")).ShouldBeFalse();

        await ReconnectAsync(harness);
        await AssignAsync(harness, ToOffset(0, 5));

        harness.GetChannel(0).IsEnding.ShouldBeFalse();
        CountReconnects(harness).ShouldBe(0);
    }

    // The message of the lost partition is still being processed
    [Fact]
    public async Task OnPartitionsLost_ShouldNotExceedMaxDegreeOfParallelism_WhenOtherPartitionIsAssigned()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { MaxDegreeOfParallelism = 1 });
        Gate gate = await LoseWhileProcessingAsync(harness);

        await AssignAsync(harness, ToOffset(1, 0));
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.IsReaderWaitingForSlot);
        harness.Handled.Count.ShouldBe(1);

        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Stored.ShouldBe([ToOffset(1, 1)]);
    }

    // The message of the lost partition began when there were fewer partitions than slots
    [Fact]
    public async Task OnPartitionsLost_ShouldNotExceedMaxDegreeOfParallelism_WhenMorePartitionsThanFreeSlotsAreAssigned()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { MaxDegreeOfParallelism = 2 });
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (_, _) => release.Task.WaitAsync(Timeout, CancellationToken.None);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);

        await LoseAsync(harness, 0);
        await AssignAsync(harness, ToOffset(1, 0), ToOffset(2, 0));
        await harness.DeliverAsync((1, 0), (2, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2 && harness.IsReaderWaitingForSlot);
        harness.Handled.Count.ShouldBe(2);

        release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task OnPartitionsRevoked_ShouldRefuseOffsetsOfLostProcessing_WhenAssignedAgainAfterLoss()
    {
        await using LifecycleHarness harness = new();
        Gate gate = await LoseWhileProcessingAsync(harness);
        await AssignAsync(harness, new TopicPartitionOffset("topic", 0, Offset.Unset));

        // Unlike the loss, the revocation waits for the processing
        Task revocation = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });
        await LifecycleHarness.WaitUntilAsync(() => harness.Consumer.StatusInfo.Status == ConsumerStatus.Started);
        KafkaOffset[] storableOffsets = [.. GetStorableOffsets(harness.Consumer, harness.Contexts.Single(), true)];
        gate.Release.TrySetResult(true);
        await revocation;

        storableOffsets.ShouldBeEmpty();
        harness.Stored.ShouldBeEmpty();
    }

    // The processing is completed, and the new assignment read the offsets stored by then
    [Theory]
    [InlineData(true, new[] { 0 })]
    [InlineData(false, new[] { 0 })]
    [InlineData(false, new[] { 0, 1 })]
    public async Task OnPartitionsLost_ShouldReadPartitionFromStoredOffset_WhenAssignedWhileRestartIsPending(
        bool isIndependent,
        int[] assignedPartitions)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true) with
        {
            ProcessPartitionsIndependently = isIndependent
        });
        await harness.StartAsync(0);
        Gate restart = await HoldRestartOfRolledBackChannelAsync(harness);
        PartitionChannel lostChannel = harness.GetChannel(0);
        harness.OnMessage = null;
        await LoseAsync(harness, 0);
        harness.SetStoredOffsets(new KafkaOffset("topic", 0, 4));

        IReadOnlyCollection<TopicPartitionOffset> returnedOffsets = [];
        await harness.PollAsync(() =>
        {
            returnedOffsets = harness.Consumer.OnPartitionsAssigned(
                [.. assignedPartitions.Select(partition => new TopicPartitionOffset("topic", partition, Offset.Unset))]);

            return null;
        });
        restart.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Channels.GetRegisteredChannels().Contains(lostChannel));

        returnedOffsets.ShouldContain(ToOffset(0, 5));
        await harness.DeliverAsync((0, 5));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Last().Offset == 5);

        harness.GetChannel(0).IsEnding.ShouldBeFalse();
        harness.Seeks.ShouldBeEmpty();
        CountReconnects(harness).ShouldBe(0);
    }

    [Fact]
    public async Task GetTransactionOffsets_ShouldThrow_WhenPartitionWasLost()
    {
        await using LifecycleHarness harness = new();
        IConsumerGroupMetadata metadata = Substitute.For<IConsumerGroupMetadata>();
        harness.Client.GetConsumerGroupMetadata().Returns(metadata);
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        ConsumerPipelineContext context = harness.Contexts.Single();

        (IReadOnlyCollection<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata) =
            harness.Consumer.GetTransactionOffsets(context);
        offsets.ShouldBe([ToOffset(0, 1)]);
        groupMetadata.ShouldBeSameAs(metadata);

        await LoseAsync(harness, 0, 1);
        await AssignAsync(harness, ToOffset(0, 0));

        Should.Throw<InvalidOperationException>(() => harness.Consumer.GetTransactionOffsets(context)).Message.ShouldContain("topic [[0]]");
        gate.Release.TrySetResult(true);
    }

    [Fact]
    public async Task OnPartitionsLost_ShouldRefuseOnlyOffsetsOfLostPartitions_WhenOthersAreBeingProcessed()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (_, _) => release.Task.WaitAsync(Timeout, CancellationToken.None);
        harness.Client.GetConsumerGroupMetadata().Returns(Substitute.For<IConsumerGroupMetadata>());
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0), (0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);
        KafkaOffset retainedOffset = harness.Handled.Single(offset => offset.TopicPartition.Partition == 1);
        ConsumerPipelineContext retainedContext = harness.GetContext(1, 0);
        ConsumerPipelineContext lostContext = harness.GetContext(0, 0);

        await LoseAsync(harness, 0);

        GetStorableOffsets(harness.Consumer, retainedContext, true).ShouldBe([retainedOffset]);
        harness.Consumer.GetTransactionOffsets(retainedContext).Offsets.ShouldBe([ToOffset(1, 1)]);
        GetStorableOffsets(harness.Consumer, lostContext, true).ShouldBeEmpty();
        Should.Throw<InvalidOperationException>(() => harness.Consumer.GetTransactionOffsets(lostContext))
            .Message.ShouldContain("topic [[0]]");
        release.TrySetResult(true);
    }

    // Read after a loss, it could be the metadata of the next membership, which the broker accepts
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The thread is joined before the harness is disposed")]
    public async Task GetTransactionOffsets_ShouldReadMetadataBeforePartitionCanBeLost()
    {
        await using LifecycleHarness harness = new();
        IConsumerGroupMetadata metadata = Substitute.For<IConsumerGroupMetadata>();
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        ConsumerPipelineContext context = harness.Contexts.Single();
        Thread losing = new(() => harness.Lose(0)) { IsBackground = true };
        bool isLostBeforeMetadata = true;

        harness.Client.GetConsumerGroupMetadata().Returns(_ =>
        {
            losing.Start();
            isLostBeforeMetadata = losing.Join(TimeSpan.FromMilliseconds(200));

            return metadata;
        });

        harness.Consumer.GetTransactionOffsets(context).GroupMetadata.ShouldBeSameAs(metadata);

        losing.Join(Timeout).ShouldBeTrue();
        isLostBeforeMetadata.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => harness.Consumer.GetTransactionOffsets(context));
        gate.Release.TrySetResult(true);
    }

    private static Task LoseAsync(LifecycleHarness harness, params int[] partitions) =>
        harness.PollAsync(() =>
        {
            harness.Lose(partitions);

            return null;
        });

    private static Task AssignAsync(LifecycleHarness harness, params TopicPartitionOffset[] offsets) =>
        harness.PollAsync(() =>
        {
            harness.AssignOffsets(offsets);

            return null;
        });

    // Loses the partition while its first record is being processed, which is committed once the gate is released
    private static async Task<Gate> LoseWhileProcessingAsync(LifecycleHarness harness)
    {
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        await LoseAsync(harness, 0);

        return gate;
    }

    // What the client does when reconnecting, once its reconnection was requested
    private static async Task ReconnectAsync(LifecycleHarness harness)
    {
        harness.Consumer.ResetAssignment([]);
        await harness.RaiseClientInitializedAsync();
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
    }

    private static Gate HoldFirstCommit(LifecycleHarness harness)
    {
        Gate gate = new();

        harness.OnMessage = async (offset, _) =>
        {
            if (gate.Started.TrySetResult(true))
                await gate.Release.Task.WaitAsync(Timeout, CancellationToken.None);

            await harness.Consumer.CommitAsync(offset);
            harness.HandlerCommits.Enqueue(offset);
        };

        return gate;
    }

    private static async Task StopAsync(LifecycleHarness harness)
    {
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
    }

    private static int CountReconnects(LifecycleHarness harness) =>
        harness.Client.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IBrokerClient.ReconnectAsync));

    private static int CountDisconnects(LifecycleHarness harness) =>
        harness.Client.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IBrokerClient.DisconnectAsync));

    private static async Task WaitUntilStartedAgainAsync(LifecycleHarness harness)
    {
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Channels.GetChannel(LifecycleHarness.ToTopicPartition(0)) is { IsEnding: false });
        LifecycleHarness.WaitForAssignmentLock(harness.Consumer);
        await harness.PollAsync(() => null);
    }
}
