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
    [InlineData("ConsumeLoopHandler started")] // The assignment was read already, but the consumer is still starting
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

        // The records returned by the last poll of the stopping loop would be dropped, to be consumed again after a seek
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog("Consume loop stopped"));

        await harness.DeliverAsync((1, 0), (1, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        // Every following start reads the partition as well
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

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

        harness.Channels.IsReading(new TopicPartition("topic", 0)).ShouldBeFalse();

        // The client is still connected if the disconnect fails before closing the native consumer
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        harness.Client.Status.Returns(ClientStatus.Initialized);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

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
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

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

        Task revoke = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        // The revoked callback waits for the message being processed, while the consumer is stopped and started again
        await active.ReaderStopped.Task.WaitAsync(Timeout);
        PartitionChannel revokedChannel = harness.GetChannel(0).ShouldNotBeNull();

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
    public async Task Start_ShouldReadRetainedPartitions_WhenReplayIsSupersededWhileSharingOneChannel()
    {
        await using PollHarness harness = new(independent: false, cooperative: true);
        await harness.StartAsync(0, 1);

        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> starting = NewSignal();
        TaskCompletionSource<bool> revoking = NewSignal();
        TaskCompletionSource<bool> restarted = NewSignal();

        // The last poll of the stopping loop runs two callbacks: the first one creates the channel read by the starting consumer, which
        // is stopped by the second one after the start superseded the replay of the retained partitions
        Task lastPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            starting.Task.Wait(Timeout);
            harness.Assign(2);

            harness.BeforeChannelStop = () =>
            {
                revoking.TrySetResult(true);
                restarted.Task.Wait(Timeout);
            };

            harness.Revoke(0);
            harness.BeforeChannelStop = null;

            return null;
        });

        await polling.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        harness.OnLog = log =>
        {
            if (!log.StartsWith("Starting consumer...", StringComparison.Ordinal))
                return;

            starting.TrySetResult(true);
            revoking.Task.Wait(Timeout);
        };

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        harness.OnLog = null;

        revoking.Task.IsCompleted.ShouldBeTrue();

        restarted.TrySetResult(true);
        await lastPoll;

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

        // The first revocation pauses the retained partition to replay it, but the stop defeats the replay
        Task lastPoll = harness.PollAsync(() =>
        {
            harness.Revoke(0);
            harness.Revoke(1);

            return null;
        });

        await active.ReaderStopped.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await lastPoll;
        await harness.PollingStopped.WaitAsync(Timeout);

        harness.Paused.ShouldBe([new TopicPartition("topic", 1)]);

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.PollAsync(() => null);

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
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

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
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.PollAsync(() => null);

        harness.NativeAssignment.ShouldBeEmpty();
        harness.Seeks.ShouldBeEmpty();
        harness.Channels.IsReading(new TopicPartition("topic", 9)).ShouldBeFalse();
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
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.PollAsync(() => null);

        // The native client would reject the seek of a partition that isn't assigned
        harness.Seeks.ShouldBeEmpty();
        harness.Channels.IsReading(new TopicPartition("topic", 0)).ShouldBeFalse();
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
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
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
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.PollAsync(() => null);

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
}
