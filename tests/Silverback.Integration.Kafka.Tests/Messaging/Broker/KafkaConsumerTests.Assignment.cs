// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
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

        // Not owned anymore: a late commit must not reach the native client
        await harness.Consumer.CommitAsync(new KafkaOffset(new TopicPartitionOffset("topic", 0, 0)));

        harness.StoredOffset(0).ShouldBe(0);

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

    [Fact]
    public async Task ResetAssignment_ShouldMakeStartIgnorePreviousPartitions_WhenRebalanceCallbackFailed()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);
        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);

        await harness.PollAsync(() =>
        {
            harness.Consumer.ResetAssignment([]);

            return null;
        });

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        // The native client would reject the seek of a partition that isn't assigned
        harness.Seeks.ShouldBeEmpty();
        harness.GetChannel(0).ShouldBeNull();
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
        harness.Errors.ShouldBeEmpty();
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

        harness.Consumer.ResetAssignment([new TopicPartition("topic", 0)]);
        await harness.RaiseClientInitializedAsync().AsTask().WaitAsync(Timeout);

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
}
