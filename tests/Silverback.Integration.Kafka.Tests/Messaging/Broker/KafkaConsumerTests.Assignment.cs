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
using NSubstitute.Extensions;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Theory]
    [InlineData("Stopping consumer...")] // The consumer is flagged as stopping, but it's still reading
    [InlineData("Starting consumer...")] // The consumer is flagged as starting, but the assignment wasn't read yet
    [InlineData("ConsumeLoopHandler started")] // The consume loop is about to read the assignment, or did it already
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task Start_ShouldReadPartitionAssignedWhileStoppingOrStarting(string assignedOnLog)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);

        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> phaseReached = NewSignal();
        bool isAssignedInPhase = false;

        Task lastPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            phaseReached.Task.Wait(Timeout);
            harness.AssignOffsets([new TopicPartitionOffset("topic", 1, 0)]);

            return null;
        });

        await polling.Task.WaitAsync(Timeout);

        // Holds the stop or the start until the rebalance callback returned
        harness.OnLog = log =>
        {
            if (!log.StartsWith(assignedOnLog, StringComparison.Ordinal))
                return;

            phaseReached.TrySetResult(true);
            isAssignedInPhase = lastPoll.Wait(Timeout);
        };

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        harness.OnLog = null;

        isAssignedInPhase.ShouldBeTrue();
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);

        // The assignment is read before the first poll of the new loop
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog("Consume loop stopped"));
        await harness.WaitUntilRestartedAsync();

        await harness.DeliverAsync((1, 0), (1, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        // Every following start reads the partition as well
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        await harness.DeliverAsync((1, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);

        harness.Handled.Select(offset => (offset.TopicPartition.Partition.Value, offset.Offset.Value)).ShouldBe([(1, 0L), (1, 1L), (1, 2L)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task OnPartitionsAssigned_ShouldNotSetConnectedStatusBeforeStart_WhenConsumerIsStopped()
    {
        await using LifecycleHarness harness = new();
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> stopped = NewSignal();

        Task lastPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            stopped.Task.Wait(Timeout);
            harness.AssignOffsets([new TopicPartitionOffset("topic", 0, 0)]);

            return null;
        });

        await polling.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        stopped.TrySetResult(true);
        await lastPoll;

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        harness.Errors.ShouldBeEmpty();
    }

    // The connected status doesn't depend on the previous consume loop, which can still be polling or waiting for a revocation
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task Start_ShouldSetConnectedStatus_WhenPreviousConsumeLoopIsStillPolling()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);

        Gate poll = new();
        Task lastPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return null;
        });

        try
        {
            await poll.Started.Task.WaitAsync(Timeout);
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        }
        finally
        {
            poll.Release.TrySetResult(true);
        }

        await lastPoll;
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task Start_ShouldRestoreConnectedStatus_WhenPreviousConsumeLoopRevokesSomePartitions()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        await harness.StartAsync(0, 1);

        Gate poll = new();
        ConsumerStatus? revokedStatus = null;
        Task lastPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();
            harness.Revoke(1);
            revokedStatus = harness.Consumer.StatusInfo.Status;

            return null;
        });

        try
        {
            await poll.Started.Task.WaitAsync(Timeout);
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            poll.Release.TrySetResult(true);
        }

        await lastPoll;
        revokedStatus.ShouldBe(ConsumerStatus.Started);

        // The other partition is read again before the rebalance is completed
        await harness.PollAsync(() => null);
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_ShouldReadPartitionAssignedWhileDisconnecting_WhenDisconnectFailed(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Client.Status.Returns(ClientStatus.Disconnecting);
            harness.Assign(0);

            return null;
        });

        harness.GetChannel(0).ShouldBeNull();

        // The client is still connected if the disconnect fails before closing the native consumer
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        harness.Client.Status.Returns(ClientStatus.Initialized);
        await harness.StartAgainAsync();

        await harness.DeliverAsync((0, 0));
        await harness.WaitForCommitAsync(0, 1);

        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_ShouldReadEveryPartition_WhenAssignedIncrementally()
    {
        await using PollHarness harness = new(independent: true, cooperative: true);
        await harness.StartAsync(0);
        await harness.PollAsync(() =>
        {
            harness.Assign(1);

            return null;
        });

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        await harness.DeliverAsync((0, 0), (1, 0));
        await harness.WaitForCommitAsync(0, 1);
        await harness.WaitForCommitAsync(1, 1);

        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The revocation is awaited before the harness is disposed")]
    public async Task Start_ShouldNotReadPartitionBeingRevoked(bool independent)
    {
        await using PollHarness harness = new(independent, cooperative: true);
        await harness.StartAsync(0, 1);

        ProcessingGate active = harness.Block(0, 0);
        active.IgnoreCancellation = true;
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel revokedChannel = harness.GetChannel(0).ShouldNotBeNull();
        PartitionChannel retainedChannel = harness.GetChannel(1).ShouldNotBeNull();

        Task revoke = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        // The revoked callback waits for the message being processed, while the consumer is stopped and started again
        await PollHarness.WaitUntilRevocationWaitsAsync(revokedChannel);

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        if (independent)
            harness.GetChannel(0).ShouldBeSameAs(revokedChannel);

        revoke.IsCompleted.ShouldBeFalse();

        active.Release.TrySetResult(true);
        await revoke;
        await harness.WaitForRestartAsync(1, retainedChannel);
        await harness.DeliverAsync((1, 0));
        await harness.WaitForCommitAsync(1, 1);

        if (independent)
            harness.GetChannel(0).ShouldBeNull();

        harness.Completed.Select(delivery => (delivery.Partition, delivery.Offset)).ShouldBe([(1, 0L)]);
        harness.Seeks.ShouldNotContain(offset => offset.Partition.Value == 0);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task Start_ShouldReadRetainedPartitions_WhenLastPollOfStoppingLoopRebalancesWhileSharingOneChannel()
    {
        await using PollHarness harness = new(independent: false, cooperative: true);
        await harness.StartAsync(0, 1);

        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> starting = NewSignal();
        TaskCompletionSource<bool> assigned = NewSignal();
        TaskCompletionSource<bool> restarted = NewSignal();

        // The last poll of the stopping loop runs two callbacks: the first one while the consumer is starting, and the second one once it's
        // started, but before the new loop reads the assignment
        Task lastPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            starting.Task.Wait(Timeout);
            harness.Assign(2);
            assigned.TrySetResult(true);
            restarted.Task.Wait(Timeout);
            harness.Revoke(0);

            return null;
        });

        await polling.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        harness.OnLog = log =>
        {
            if (!log.StartsWith("Starting consumer...", StringComparison.Ordinal))
                return;

            starting.TrySetResult(true);
            assigned.Task.Wait(Timeout);
        };

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        harness.OnLog = null;

        assigned.Task.IsCompleted.ShouldBeTrue();

        restarted.TrySetResult(true);
        await lastPoll;
        await PollHarness.WaitUntilAsync(() => harness.GetChannel(1) is { IsEnding: false });
        await harness.PollAsync(() => null);

        await harness.DeliverAsync((1, 0), (2, 0));
        await harness.WaitForCommitAsync(1, 1);
        await harness.WaitForCommitAsync(2, 1);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
        harness.Paused.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task Start_ShouldNotResumePausedPartition_WhenItWasRevokedWhileStopping()
    {
        await using PollHarness harness = new(independent: false, cooperative: true);
        await harness.StartAsync(0, 1);

        ProcessingGate active = harness.Block(1, 0);
        active.IgnoreCancellation = true;
        active.SkipCommit = true;
        await harness.DeliverAsync((1, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(1).ShouldNotBeNull();

        // The first revocation pauses the retained partition to replay it, but the stop defeats the replay
        Task lastPoll = harness.PollAsync(() =>
        {
            harness.Revoke(0);
            harness.Revoke(1);

            return null;
        });

        await PollHarness.WaitUntilRevocationWaitsAsync(channel);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await lastPoll;
        await harness.PollingStopped.WaitAsync(Timeout);

        harness.Paused.ShouldBe([new TopicPartition("topic", 1)]);

        await harness.StartAgainAsync();

        // The native client would reject the resume of a partition that isn't assigned
        harness.Resumes.ShouldBeEmpty();

        await harness.PollAsync(() =>
        {
            harness.Assign(1);

            return harness.Record(1, 0);
        });
        await harness.WaitForCommitAsync(1, 1);

        harness.Resumes.ShouldBe([new TopicPartition("topic", 1)]);
        harness.Paused.ShouldBeEmpty();
        harness.Seeks.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, null)]
    [InlineData(null, GroupProtocol.Consumer)]
    public async Task Start_ShouldReadRetainedPartitions_WhenProtocolIsCooperative(
        PartitionAssignmentStrategy? strategy,
        GroupProtocol? groupProtocol)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = strategy,
            GroupProtocol = groupProtocol
        });
        await harness.StartAsync(0, 1);
        await harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);

        await harness.DeliverAsync((0, 0), (1, 0));
        await LifecycleHarness.WaitUntilAsync(() => !harness.HandlerCommits.IsEmpty);

        harness.Handled.ShouldHaveSingleItem().TopicPartition.ShouldBe(new TopicPartition("topic", 1));
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_ShouldNotReadPartitionAddedByCallback_WhenEagerAssignmentIsRevoked()
    {
        await using PollHarness harness = new();

        // A user callback can add a partition to the eager assignment. It isn't listed when the group's partitions are revoked, but the
        // client unassigns it as well.
        await harness.StartAsync(0, 9);
        ProcessingGate active = harness.Block(9, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((9, 0));
        await active.Started.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);

        await harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.NativeAssignment.ShouldBeEmpty();
        harness.Seeks.ShouldBeEmpty();
        harness.GetChannel(9).ShouldBeNull();
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
        harness.Errors.ShouldBeEmpty();
    }

    // The client dropped the assignment. The failure isn't handled if the consumer is stopping.
    [Fact]
    public async Task TryHandleRebalanceFailure_ShouldForgetPartitionsAndReconnectAtNextStart_WhenStopping()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        await StopAsync(harness);

        harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test")).ShouldBeFalse();
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        harness.Consumer.StatusInfo.Status.ShouldNotBe(ConsumerStatus.Connected);
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        // The client would reject the seek of a partition that isn't assigned
        harness.Seeks.ShouldBeEmpty();
        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task TryHandleRebalanceFailure_ShouldForgetUncommittedOffsets()
    {
        await using LifecycleHarness harness = new();
        harness.OnCommit = () => new CommittedOffsets(null, new Error(ErrorCode.Local_TimedOut));
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.ShouldHaveCommittedAsync(1);

        harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test")).ShouldBeFalse();
        harness.Consumer.CommitStoredOffsets();

        await harness.ShouldHaveCommittedAsync(1);
    }

    // The client keeps the assignment, or it couldn't be closed anymore
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryHandleRebalanceFailure_ShouldKeepAssignmentAndReconnectOrStop_WhenRebalanceIsCooperative(bool enableAutoRecovery)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            EnableAutoRecovery = enableAutoRecovery
        });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test"))
                .ShouldBeTrue();

            return null;
        });
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) + CountDisconnects(harness) > 0);

        CountReconnects(harness).ShouldBe(enableAutoRecovery ? 1 : 0);
        CountDisconnects(harness).ShouldBe(enableAutoRecovery ? 0 : 1);
        harness.Stored.ShouldBe([ToOffset(0, 1)]);
        harness.Channels.GetChannel(LifecycleHarness.ToTopicPartition(1)).ShouldBeNull();
    }

    [Fact]
    public async Task TryHandleRebalanceFailure_ShouldReconnectAtNextStart_WhenRebalanceIsCooperativeAndConsumerIsStopping()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        await harness.StartAsync(0);
        await StopAsync(harness);

        harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test")).ShouldBeTrue();
        CountReconnects(harness).ShouldBe(0);
        harness.HasLog("Consuming canceled").ShouldBeTrue();
        harness.HasLog("Error occurred trying to pull next message").ShouldBeFalse();
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
    }

    // Otherwise the consumer would disconnect, or notify the application, without having read the partition
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryHandleRebalanceFailure_ShouldCatchUpOnlyWithRemainingPartitions_WhenRebalanceIsCooperative(bool isAssigning)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = CatchUpMode.KeepConsuming,
            EnableAutoRecovery = true
        });
        await harness.StartAsync(0);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();

        // The end of partition is polled before the loop is stopped by the reconnection
        await harness.PollAsync(() =>
        {
            if (isAssigning)
                harness.Consumer.OnPartitionsAssigning([LifecycleHarness.ToTopicPartition(1)]);

            harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test"));

            return new ConsumeResult<byte[]?, byte[]?>
            {
                IsPartitionEOF = true,
                TopicPartitionOffset = ToOffset(0, 0)
            };
        });
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        // Notified by its own task
        if (isAssigning)
            caughtUp.IsCompleted.ShouldBeFalse();
        else
            await caughtUp.WaitAsync(Timeout);
    }

    // The partition is assigned by the poll in progress, and the last message of the other one is committed afterward. Otherwise the consumer
    // would disconnect, or notify the application, without having read the partition.
    [Theory]
    [InlineData(true, CatchUpMode.Disconnect)]
    [InlineData(false, CatchUpMode.Disconnect)]
    [InlineData(true, CatchUpMode.KeepConsuming)]
    [InlineData(false, CatchUpMode.KeepConsuming)]
    public async Task OnPartitionsAssigned_ShouldNotCatchUpWithoutNewPartition_WhenStopOrReconnectIsRequested(
        bool isReconnecting,
        CatchUpMode catchUpMode)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = catchUpMode
        });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);

        await harness.PollAsync(() =>
        {
            ValueTask request = isReconnecting ? harness.Consumer.TriggerReconnectAsync() : harness.Consumer.StopAsync(false);
            request.AsTask().Wait(Timeout).ShouldBeTrue();
            harness.AssignOffsets([ToOffset(1, 0)]);

            return null;
        });
        PartitionChannel channel = harness.GetChannel(0);
        gate.Release.TrySetResult(true);
        await channel.Incarnation!.Dead.WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() =>
            isReconnecting ? CountReconnects(harness) == 1 : harness.Consumer.StatusInfo.Status == ConsumerStatus.Stopped);

        harness.Stored.ShouldBe([ToOffset(0, 1)]);
        caughtUp.IsCompleted.ShouldBeFalse();
        CountDisconnects(harness).ShouldBe(0);
    }

    // Confluent.Kafka notifies an empty assignment after each cooperative revocation. The revocation by a stopping consumer doesn't make it
    // caught up, so the assignment must not either, or the client would be disconnected instead of reconnecting.
    [Theory]
    [InlineData(true, CatchUpMode.Disconnect)]
    [InlineData(false, CatchUpMode.Disconnect)]
    [InlineData(true, CatchUpMode.KeepConsuming)]
    [InlineData(false, CatchUpMode.KeepConsuming)]
    public async Task OnPartitionsAssigned_ShouldNotCatchUp_WhenOtherPartitionIsRevokedWhileStoppingOrReconnecting(
        bool isReconnecting,
        CatchUpMode catchUpMode)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = catchUpMode
        });
        await harness.StartAsync(0, 1);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverEndOfPartitionAsync(0, 0);

        await harness.PollAsync(() =>
        {
            ValueTask request = isReconnecting ? harness.Consumer.TriggerReconnectAsync() : harness.Consumer.StopAsync(false);
            request.AsTask().Wait(Timeout).ShouldBeTrue();
            harness.Revoke(1);
            harness.AssignOffsets([]);

            return null;
        });
        await LifecycleHarness.WaitUntilAsync(() =>
            isReconnecting ? CountReconnects(harness) == 1 : harness.Consumer.StatusInfo.Status == ConsumerStatus.Stopped);

        caughtUp.IsCompleted.ShouldBeFalse();
        CountDisconnects(harness).ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task OnPartitionsRevoked_ShouldCatchUp_WhenPartitionLeftIsCaughtUp()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        Gate processing = new();
        harness.OnMessage = async (_, _) =>
        {
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0, 1);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverEndOfPartitionAsync(0, 0);
        await harness.WaitUntilEndOfPartitionIsReadAsync(0, 0);
        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        await harness.DeliverAsync((1, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        caughtUp.IsCompleted.ShouldBeFalse();

        Task revokeTask = harness.PollAsync(() =>
        {
            harness.Revoke(1);

            return null;
        });

        try
        {
            // Without waiting for the message of the revoked partition
            await caughtUp.WaitAsync(Timeout);
        }
        finally
        {
            processing.Release.TrySetResult(true);
        }

        await revokeTask.WaitAsync(Timeout);
    }

    // The partition whose assigned callback failed is read only after the reconnection, also if the consumer is started again before that
    [Fact]
    public async Task OnPartitionsRevoked_ShouldNotCatchUp_WhenStartedAgainAfterFailedRebalanceCallback()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = CatchUpMode.Disconnect
        });
        await harness.StartAsync(0, 2);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverEndOfPartitionAsync(0, 0);

        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            harness.Consumer.OnPartitionsAssigning([new TopicPartition("topic", 1)]);
            harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test")).ShouldBeTrue();
            harness.Consumer.StartAsync().AsTask().Wait(Timeout).ShouldBeTrue();
            harness.Revoke(2);

            // Once the consumer is caught up, the partitions assigned afterward are ignored
            harness.Consumer.OnPartitionsAssigning([new TopicPartition("topic", 3)]);
            harness.IsPartitionCaughtUp(3).ShouldBeFalse();

            return null;
        });
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        caughtUp.IsCompleted.ShouldBeFalse();
        CountDisconnects(harness).ShouldBe(0);
    }

    // Otherwise a catch-up check running meanwhile could complete without them
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The tasks are awaited before the harness is disposed")]
    public async Task OnPartitionsAssigning_ShouldWaitForRunningCatchUpCheck_WhenRebalanceIsCooperative()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        await harness.StartAsync(0);
        TopicPartition addedPartition = LifecycleHarness.ToTopicPartition(1);
        Gate pause = new();

        // The client is paused in the same section as the checks
        harness.Client.When(client => client.Pause(Arg.Any<IEnumerable<TopicPartition>>())).Do(_ =>
        {
            pause.Started.TrySetResult(true);
            pause.Release.Task.Wait(Timeout).ShouldBeTrue();
        });
        Task pauseTask = Task.Run(() => harness.Consumer.Pause([LifecycleHarness.ToTopicPartition(0)]));
        await pause.Started.Task.WaitAsync(Timeout);

        // A thread of its own tells when it's blocked
        Thread assignThread = new(() => harness.Consumer.OnPartitionsAssigning([addedPartition])) { IsBackground = true };
        assignThread.Start();
        await LifecycleHarness.WaitUntilAsync(() =>
            !assignThread.IsAlive || assignThread.ThreadState.HasFlag(ThreadState.WaitSleepJoin));
        bool isAddedMeanwhile = !assignThread.IsAlive;
        pause.Release.TrySetResult(true);
        await pauseTask.WaitAsync(Timeout);
        assignThread.Join(Timeout).ShouldBeTrue();

        isAddedMeanwhile.ShouldBeFalse();
        harness.IsPartitionCaughtUp(1).ShouldBeFalse();
    }

    // The processing of the lost message ends, and the channel restarts, before the loop of the next start reads the assignment
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task OnPartitionsAssigned_ShouldCatchUpWithLostPartition_WhenStoppingAndChannelRestartsBeforeNextStartReadsAssignment()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        harness.Paused.ShouldNotBeEmpty();

        await harness.PollAsync(() =>
        {
            harness.Lose(0);
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            harness.AssignOffsets([ToOffset(0, 0)]);
            harness.Consumer.StartAsync().AsTask().Wait(Timeout).ShouldBeTrue();
            gate.Release.TrySetResult(true);
            LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetChannel(new TopicPartition("topic", 0)) is { IsEnding: false })
                .Wait(Timeout)
                .ShouldBeTrue();

            return null;
        });
        await harness.WaitUntilRestartedAsync();

        harness.Paused.ShouldBeEmpty();
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await caughtUp.WaitAsync(Timeout);
    }

    // The last message of the partition left, or its end, comes after the revocation. An accepted request that isn't carried out yet counts as
    // stopping.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OnPartitionsRevoked_ShouldNotCatchUpWithPartitionLeft_WhenStopping(bool isRequestCarriedOut, bool isCommittedAfterward)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = CatchUpMode.Disconnect
        });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0, 1);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();

        if (isCommittedAfterward)
        {
            await harness.DeliverAsync((0, 0));
            await gate.Started.Task.WaitAsync(Timeout);
            await harness.DeliverEndOfPartitionAsync(0, 1);
        }

        PartitionChannel channel = harness.GetChannel(0);
        await harness.PollAsync(() =>
        {
            if (isRequestCarriedOut)
                harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            else
                harness.Consumer.CancelProcessingTokenForTest();

            harness.Revoke(1);
            harness.AssignOffsets([]);

            return isCommittedAfterward
                ? null
                : new ConsumeResult<byte[]?, byte[]?>
                {
                    IsPartitionEOF = true,
                    TopicPartitionOffset = ToOffset(0, 0)
                };
        });
        gate.Release.TrySetResult(true);
        await channel.Incarnation!.Dead.WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));

        caughtUp.IsCompleted.ShouldBeFalse();
        CountDisconnects(harness).ShouldBe(0);
    }

    // The native consumer unassigns also the partition that the callback of the user added to the assignment, which isn't listed
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnPartitionsRevoked_ShouldCatchUpOnlyWithNextAssignment_WhenRebalanceIsNotCooperative(bool isAddedPartitionCaughtUp)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync(0, 5);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();

        if (isAddedPartitionCaughtUp)
            await harness.DeliverEndOfPartitionAsync(5, 0);

        await harness.PollAsync(() =>
        {
            harness.Revoke(0);
            harness.AssignOffsets([ToOffset(1, 0)]);

            return null;
        });
        caughtUp.IsCompleted.ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(1, 0);

        await caughtUp.WaitAsync(Timeout);
    }

    // The stopping consumer doesn't notify that it's caught up with the partition left, whose end isn't polled again
    [Fact]
    public async Task Start_ShouldCatchUp_WhenOtherPartitionWasRevokedWhileStopping()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        await harness.StartAsync(0, 1);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverEndOfPartitionAsync(0, 0);

        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            harness.Revoke(1);
            harness.AssignOffsets([]);

            return null;
        });
        caughtUp.IsCompleted.ShouldBeFalse();

        await harness.StartAgainAsync();

        await caughtUp.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Start_ShouldCatchUpWithPartitionAssignedWhileStopping()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync();
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();

        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            harness.AssignOffsets([ToOffset(0, 0)]);

            return null;
        });
        await harness.StartAgainAsync();
        caughtUp.IsCompleted.ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(0, 0);

        await caughtUp.WaitAsync(Timeout);
    }

    // The callback of the user can take a while, e.g. to read the start offsets from a database
    [Fact]
    public async Task PartitionsAssignedHandler_ShouldNotCatchUpWithoutNewPartition_WhenCommittingDuringCallback()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);

        await harness.PollAsync(() =>
        {
            InvokeAssignedHandler(harness, [1], CommitAndReturnPartitions);

            return null;
        });

        caughtUp.IsCompleted.ShouldBeFalse();
        await harness.DeliverEndOfPartitionAsync(1, 0);
        await caughtUp.WaitAsync(Timeout);

        IEnumerable<TopicPartitionOffset>? CommitAndReturnPartitions(IReadOnlyCollection<TopicPartition> partitions)
        {
            gate.Release.TrySetResult(true);
            LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0)).Wait(Timeout).ShouldBeTrue();

            return null;
        }
    }

    [Fact]
    public async Task PartitionsAssignedHandler_ShouldCatchUpOnlyWithReturnedPartitions_WhenRebalanceIsNotCooperative()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync();
        Task caughtUp = harness.Consumer.WaitUntilCaughtUpAsync();

        await harness.PollAsync(() =>
        {
            InvokeAssignedHandler(harness, [0, 1], _ => [ToOffset(0, 0)]);

            return null;
        });
        await harness.DeliverEndOfPartitionAsync(0, 0);

        await caughtUp.WaitAsync(Timeout);
    }

    // The consumer was started again before the failure, whose reconnection was then superseded
    [Fact]
    public async Task OnPartitionsAssigned_ShouldReconnectWithoutReadingStore_WhenPreviousRebalanceCallbackFailed()
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        await harness.StartAsync(0);
        harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test")).ShouldBeFalse();
        bool isStoreRead = false;
        harness.BeforeGetStore = () => isStoreRead = true;

        await AssignAsync(harness, new TopicPartitionOffset("topic", 1, Offset.Unset));
        await LifecycleHarness.WaitUntilAsync(() => CountReconnects(harness) == 1);

        isStoreRead.ShouldBeFalse();
        harness.Channels.GetChannel(LifecycleHarness.ToTopicPartition(1)).ShouldBeNull();
    }

    [Fact]
    public async Task ResetAssignment_ShouldMakeEveryStartReadStaticPartitions()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                configuration.Endpoints.Single() with
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>([new TopicPartitionOffset("topic", 0, Offset.Unset)])
                }
            ])
        });

        await harness.RaiseClientInitializedAsync(ToOffset(0, Unset)).AsTask().WaitAsync(Timeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The client resets a start offset that doesn't exist (anymore): seeking to it again would skip the records produced in the meantime
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback is awaited before the harness is disposed")]
    public async Task ResetAssignment_ShouldMakeRetryStartFromFirstRecord_WhenItFollowsStartOffset()
    {
        await using LifecycleHarness harness = new();
        harness.Consumer.ResetAssignment([ToOffset(0, 10)]);
        await harness.Consumer.StartAsync();
        harness.OnMessage = async (offset, _) => await harness.Consumer.RollbackAsync(offset);

        await harness.DeliverAsync((0, 100));
        await LifecycleHarness.WaitUntilAsync(() => !harness.Seeks.IsEmpty);

        harness.Seeks.ShouldBe([ToOffset(0, 100)]);
    }

    [Fact]
    public async Task ResetAssignment_ShouldNotMakeStartSeekStartOffset_WhenNoRecordWasPolled()
    {
        await using LifecycleHarness harness = new();
        harness.Consumer.ResetAssignment([ToOffset(0, 10)]);

        await harness.Consumer.StartAsync();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();
        await DeliverAndWaitAsync(harness, (0, 100));

        harness.Seeks.ShouldBeEmpty();
    }

    [Fact]
    public async Task ResetAssignment_ShouldMakeStartIgnorePreviousPartitions_WhenStartingBeforeInitializedHandlers()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0, 1);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        // The user starts the consumer right after the reconnected client is initialized, before its handlers run
        harness.Consumer.ResetAssignment([]);
        await harness.StartAgainAsync();

        harness.GetChannel(0).ShouldBeNull();
        harness.GetChannel(1).ShouldBeNull();
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        await harness.RaiseClientInitializedAsync().AsTask().WaitAsync(Timeout);
        await harness.PollAsync(() =>
        {
            harness.Assign(1);

            return harness.Record(1, 0);
        });
        await harness.WaitForCommitAsync(1, 1);

        harness.GetChannel(0).ShouldBeNull();
        harness.Seeks.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_ShouldNotForgetPolledRecords_WhenInitializedHandlersRunAfterwards()
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        BrokerClient client = Substitute.For<BrokerClient>("client", TimeProvider.System, Substitute.For<ISilverbackLogger>());
        await harness.Client.Initializing.InvokeAsync(client);

        // The user starts the consumer right after the client is initialized, before its handlers run
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await gate.Started.Task.WaitAsync(Timeout);
        await harness.Client.Initialized.InvokeAsync(client);

        // Released only once its channel is ending: otherwise the following records could be processed and committed before the stop
        PartitionChannel channel = harness.GetChannel(0);
        Task stop = harness.Consumer.StopAsync().AsTask();
        await LifecycleHarness.WaitUntilAsync(() => channel.IsEnding);
        gate.Release.TrySetResult(true);
        await stop.WaitAsync(Timeout);
        await harness.StartAgainAsync();

        // None of the polled records was committed: they are consumed again
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);
        harness.Stored.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(5L, true)]
    [InlineData(-1L, false)] // Offset.End
    [InlineData(-1001L, false)] // Offset.Unset
    public async Task Start_ShouldSeekToAssignedOffset_WhenNoRecordWasPolled(long assignedOffset, bool isSought)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync([ToOffset(0, assignedOffset)]);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        // The end of the partition is reported again only after a seek. A special offset would be resolved again, skipping the records
        // produced while the consumer was stopped.
        harness.Seeks.ShouldBe(isSought ? [ToOffset(0, assignedOffset)] : []);

        await harness.DeliverAsync((0, 5));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Errors.ShouldBeEmpty();
    }

    // Through the handler registered in the client builder, which invokes the callback of the user first
    private static void InvokeAssignedHandler(
        LifecycleHarness harness,
        int[] partitions,
        Func<IReadOnlyCollection<TopicPartition>, IEnumerable<TopicPartitionOffset>?> callbackFunction)
    {
        IKafkaPartitionsAssignedCallback callback = Substitute.For<IKafkaPartitionsAssignedCallback>();
        callback.When(substitute => substitute.OnPartitionsAssigned(Arg.Any<KafkaPartitionsAssignedCallbackContext>()))
            .Do(call =>
            {
                KafkaPartitionsAssignedCallbackContext context = call.Arg<KafkaPartitionsAssignedCallbackContext>();
                IEnumerable<TopicPartitionOffset>? offsets = callbackFunction.Invoke(context.Partitions);

                if (offsets != null)
                    context.Offsets = [.. offsets];
            });

        harness.CallbacksInvoker
            .When(invoker => invoker.Invoke(
                Arg.Any<Action<IKafkaPartitionsAssignedCallback>>(),
                Arg.Any<IServiceProvider?>(),
                Arg.Any<bool>()))
            .Do(call => call.Arg<Action<IKafkaPartitionsAssignedCallback>>().Invoke(callback));
        harness.Client.Consumer.Returns(harness.Consumer);

        IConfluentConsumerBuilder builder = Substitute.For<IConfluentConsumerBuilder>();
        builder.ReturnsForAll(builder);
        Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>? handler = null;
        builder.SetPartitionsAssignedHandler(
            Arg.Do<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>>(value => handler = value));
        builder.SetEventsHandlers(harness.Client, harness.CallbacksInvoker, Substitute.For<ISilverbackLogger>());

        handler.ShouldNotBeNull();
        handler.Invoke(
            Substitute.For<IConsumer<byte[]?, byte[]?>>(),
            [.. partitions.Select(partition => new TopicPartition("topic", partition))]);
    }
}
