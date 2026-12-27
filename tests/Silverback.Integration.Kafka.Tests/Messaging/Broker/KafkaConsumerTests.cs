// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Integration.Kafka.TestTypes;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ITestOutputHelper _output;

    public KafkaConsumerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Rebalance_ShouldDiscardOldBuffersAndPreserveOrder_WhenSamePollReturnsReassignedRecord(bool independent, bool cooperative)
    {
        await using PollHarness harness = new(independent, cooperative);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await active.Started.Task.WaitAsync(Timeout);

        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);
            harness.Assign(0);

            return harness.Record(0, 0);
        });

        await active.ReaderStopped.Task.WaitAsync(Timeout);

        harness.CommittedOffset(0).ShouldBe(0);
        harness.Starts.Select(item => item.Offset).ShouldBe([0L]);

        active.Release.TrySetResult(true);
        await rebalance.WaitAsync(Timeout);
        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        // The active, uncommitted record may replay. The old queued copies must never execute.
        harness.Starts.ShouldBe([new Delivery(0, 0, 1), new Delivery(0, 0, 2), new Delivery(0, 1, 2), new Delivery(0, 2, 2)]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task CooperativeRebalance_ShouldPreserveRetainedPartitionBufferAndOrdering()
    {
        await using PollHarness harness = new(true, true);
        await harness.StartAsync(0, 1);

        ProcessingGate revoked = harness.Block(0, 0);
        ProcessingGate retained = harness.Block(1, 0);
        await harness.DeliverAsync((0, 0), (1, 0), (0, 1), (1, 1), (0, 2), (1, 2));
        await Task.WhenAll(revoked.Started.Task, retained.Started.Task).WaitAsync(Timeout);

        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return harness.Record(1, 3);
        });

        await revoked.ReaderStopped.Task.WaitAsync(Timeout);

        retained.ReaderStopped.Task.IsCompleted.ShouldBeFalse();

        revoked.Release.TrySetResult(true);
        await rebalance.WaitAsync(Timeout);
        retained.Release.TrySetResult(true);
        await harness.WaitForCommitAsync(1, 4);

        harness.Starts.Where(item => item.Partition == 1).ShouldBe([new Delivery(1, 0, 1), new Delivery(1, 1, 1), new Delivery(1, 2, 1), new Delivery(1, 3, 1)]);
        harness.Starts.Where(item => item.Partition == 0).ShouldBe([new Delivery(0, 0, 1)]);
        harness.CommittedOffset(0).ShouldBe(0);

        await harness.PollAsync(() =>
        {
            harness.Assign(0);

            return harness.Record(0, 0);
        });

        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Starts.Where(item => item.Partition == 0).ShouldBe([new Delivery(0, 0, 1), new Delivery(0, 0, 2), new Delivery(0, 1, 2), new Delivery(0, 2, 2)]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Shutdown_ShouldAcceptAssignmentWithoutReadingItAndLeaveUnfinishedRecordsReplayable(bool cooperative)
    {
        await using PollHarness harness = new(true, cooperative);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();

        int assignedDuringStop = -1;
        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);
            assignedDuringStop = harness.Assign(0);

            return null;
        });

        await PollHarness.WaitUntilRevocationWaitsAsync(channel);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await rebalance.WaitAsync(Timeout);

        assignedDuringStop.ShouldBe(1);
        harness.Starts.ShouldBe([new Delivery(0, 0, 1)]);
        harness.Completed.ShouldBeEmpty();
        harness.CommittedOffset(0).ShouldBe(0);

        // The restart reads the partition assigned while stopping
        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L, 1L, 2L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ClientStatus.Initialized, 6)]
    [InlineData(ClientStatus.Disconnecting, 3)]
    public void Rebalance_ShouldAcceptAssignmentApplyingStoredOffsetsUnlessDisconnecting_WhenConsumerIsNotStarted(
        ClientStatus clientStatus,
        long expectedOffset)
    {
        IConfluentConsumerWrapper client = Substitute.For<IConfluentConsumerWrapper>();
        client.Initializing.Returns(new AsyncEvent<BrokerClient>());
        client.Initialized.Returns(new AsyncEvent<BrokerClient>());
        client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        client.Status.Returns(clientStatus);

        IKafkaOffsetStore store = Substitute.For<IKafkaOffsetStore>();
        store.GetStoredOffsets("group").Returns([new KafkaOffset("topic", 0, 5)]);

        KafkaOffsetStoreFactory storeFactory = new();
        storeFactory.AddFactory<InMemoryKafkaOffsetStoreSettings>((_, _) => store);

        using KafkaConsumer consumer = new(
            "consumer",
            client,
            new KafkaConsumerConfiguration
            {
                GroupId = "group",
                ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings(),
                Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
                [
                    new KafkaConsumerEndpointConfiguration
                    {
                        TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                            [new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)])
                    }
                ])
            },
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            storeFactory,
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());

        IReadOnlyCollection<TopicPartitionOffset> accepted = consumer.OnPartitionsAssigned([new TopicPartitionOffset("topic", 0, 3)]);

        // The disconnect revokes the assignment right away, so the offset store isn't read
        accepted.ShouldBe([new TopicPartitionOffset("topic", 0, expectedOffset)]);
        store.Received(clientStatus == ClientStatus.Disconnecting ? 0 : 1).GetStoredOffsets("group");
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Rollback_ShouldNotSeekOrResumePartitionAlreadyBeingRevoked()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await active.Started.Task.WaitAsync(Timeout);

        Task revoke = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        await active.ReaderStopped.Task.WaitAsync(Timeout);

        await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));
        active.Release.TrySetResult(true);
        await revoke.WaitAsync(Timeout);

        harness.Seeks.ShouldBeEmpty();
        harness.Resumes.ShouldBeEmpty();
        harness.CommittedOffset(0).ShouldBe(0);

        await harness.PollAsync(() =>
        {
            harness.Assign(0);

            return harness.Record(0, 0);
        });

        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Starts.ShouldBe([new Delivery(0, 0, 1), new Delivery(0, 0, 2), new Delivery(0, 1, 2), new Delivery(0, 2, 2)]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Rollback_ShouldNotRestartObsoleteAssignment_WhenRebalanceOvertakesPendingRollback(bool independent, bool reassign)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await active.Started.Task.WaitAsync(Timeout);

        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();
        TaskCompletionSource<bool> releaseRestart = NewSignal();
        harness.BeforeRestart = () => releaseRestart.Task.Wait(Timeout).ShouldBeTrue();
        await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));

        try
        {
            Task rebalance = harness.PollAsync(() =>
            {
                harness.Revoke(0);

                return null;
            });

            await PollHarness.WaitUntilRevocationWaitsAsync(channel);
            rebalance.IsCompleted.ShouldBeFalse();
            active.Release.TrySetResult(true);
            await rebalance.WaitAsync(Timeout);

            ProcessingGate? reassigned = null;

            if (reassign)
            {
                reassigned = harness.Block(0, 0);
                await harness.PollAsync(() =>
                {
                    harness.Assign(0);

                    return harness.Record(0, 0);
                });

                await harness.DeliverAsync((0, 1), (0, 2));
                await reassigned.Started.Task.WaitAsync(Timeout);
            }

            releaseRestart.TrySetResult(true);
            await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log => log.StartsWith("Skipping rollback restart", StringComparison.Ordinal)));

            // The defeated rollback neither seeks nor resumes: only the new assignment resumes the partition that it paused
            harness.Seeks.ShouldBeEmpty();
            harness.Resumes.ShouldBe(reassign ? [new TopicPartition("topic", 0)] : []);
            harness.Paused.ShouldBe(reassign ? [] : [new TopicPartition("topic", 0)]);

            if (reassigned != null)
            {
                reassigned.Release.TrySetResult(true);
                await harness.WaitForCommitAsync(0, 3);

                harness.Starts.ShouldBe([new Delivery(0, 0, 1), new Delivery(0, 0, 2), new Delivery(0, 1, 2), new Delivery(0, 2, 2)]);
            }
            else
            {
                harness.Starts.ShouldBe([new Delivery(0, 0, 1)]);
                harness.CommittedOffset(0).ShouldBe(0);
            }

            harness.UnsafeCommits.ShouldBeEmpty();
            harness.Errors.ShouldBeEmpty();
        }
        finally
        {
            releaseRestart.TrySetResult(true);
            active.Release.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_ShouldResumeCurrentAssignmentAndReplayBufferedRecordsInOrder(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await active.Started.Task.WaitAsync(Timeout);

        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();
        await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));
        await active.ReaderStopped.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await harness.WaitForRestartAsync(0, channel);

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);
        harness.Resumes.ShouldBe([new TopicPartition("topic", 0)]);

        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Starts.Select(item => item.Offset).ShouldBe([0L, 0L, 1L, 2L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_ShouldGiveReplayedOffsetNewChannelIdentity(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        PartitionChannel originalChannel = harness.GetChannel(0).ShouldNotBeNull();

        ProcessingGate original = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await original.Started.Task.WaitAsync(Timeout);

        KafkaOffset originalOffset = original.Context!.Envelope.BrokerMessageIdentifier.ShouldBeOfType<KafkaOffset>();

        originalOffset.BelongsToChannel(originalChannel.InstanceId).ShouldBeTrue();

        await harness.Consumer.RollbackAsync(originalOffset);
        await original.ReaderStopped.Task.WaitAsync(Timeout);
        original.Release.TrySetResult(true);

        PartitionChannel replacementChannel = await harness.WaitForRestartAsync(0, originalChannel);
        replacementChannel.InstanceId.ShouldNotBe(originalChannel.InstanceId);

        ProcessingGate replay = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await replay.Started.Task.WaitAsync(Timeout);

        KafkaOffset replayOffset = replay.Context!.Envelope.BrokerMessageIdentifier.ShouldBeOfType<KafkaOffset>();

        replayOffset.ShouldBe(originalOffset);
        replayOffset.BelongsToChannel(replacementChannel.InstanceId).ShouldBeTrue();
        replayOffset.BelongsToChannel(originalChannel.InstanceId).ShouldBeFalse();
        originalOffset.BelongsToChannel(originalChannel.InstanceId).ShouldBeTrue();
        originalOffset.BelongsToChannel(replacementChannel.InstanceId).ShouldBeFalse();

        await harness.Consumer.CommitAsync(originalOffset);
        await harness.Consumer.RollbackAsync(originalOffset);
        IConsumerRequestHandler requestHandler = harness.Consumer;
        requestHandler.RequestStop(originalOffset, requestHandler.ProcessingToken);

        // Refused when requested: an accepted request would cancel the processing token before returning
        requestHandler.ProcessingToken.IsCancellationRequested.ShouldBeFalse();
        harness.Logs.ShouldContain(log => log.StartsWith("Ignoring the stop request", StringComparison.Ordinal));
        replacementChannel.ReadCancellationToken.IsCancellationRequested.ShouldBeFalse();
        harness.CommittedOffset(0).ShouldBe(0);
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);

        replay.Release.TrySetResult(true);
        await harness.WaitForCommitAsync(0, 1);

        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldReplayAgain_WhenSharedTrackerStillContainsPreviousChannelOffsets()
    {
        await using PollHarness harness = new(false);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.WaitForCommitAsync(0, 1);

        for (int iteration = 0; iteration < 2; iteration++)
        {
            ProcessingGate active = harness.Block(0, 1);
            await harness.DeliverAsync((0, 1));
            await active.Started.Task.WaitAsync(Timeout);

            PartitionChannel previous = harness.GetChannel(0).ShouldNotBeNull();
            await harness.Consumer.RollbackAsync(active.Context!.Envelope.BrokerMessageIdentifier);
            await active.ReaderStopped.Task.WaitAsync(Timeout);
            active.Release.TrySetResult(true);
            await harness.WaitForRestartAsync(0, previous);

            harness.Resumes.Count.ShouldBe(iteration + 1);
        }

        harness.Seeks.Select(offset => offset.Offset.Value).ShouldBe([1L, 1L]);

        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldSeekToUserSeekTarget_WhenSharingOneChannel()
    {
        await using PollHarness harness = new(false);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        active.IgnoreCancellation = true; // Or the seek could restart the channel before the rollback
        await harness.DeliverAsync((0, 0), (0, 1));
        await active.Started.Task.WaitAsync(Timeout);

        harness.Consumer.Seek(new TopicPartitionOffset("topic", 0, 10));

        // The shared rollback replays from the tracked offsets, which the user seek replaced
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();
        await harness.Consumer.RollbackAsync(active.Context!.Envelope.BrokerMessageIdentifier);
        await active.ReaderStopped.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await harness.WaitForRestartAsync(0, channel);

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 10), new TopicPartitionOffset("topic", 0, 10)]);
        harness.Resumes.ShouldBe([new TopicPartition("topic", 0)]);

        await harness.DeliverAsync((0, 10));
        await harness.WaitForCommitAsync(0, 11);

        harness.Completed.Select(item => item.Offset).ShouldBe([10L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldTriggerRecovery_WhenResumingCurrentAssignmentFails()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);

        harness.Client.When(client => client.Resume(Arg.Any<IEnumerable<TopicPartition>>()))
            .Do(_ => throw new InvalidOperationException("Resume failed"));

        await harness.Consumer.RollbackAsync(active.Context!.Envelope.BrokerMessageIdentifier);
        await active.ReaderStopped.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(Timeout);

        harness.GetChannel(0).ShouldBeNull();
        harness.UnsafeCommits.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldNotRestartReading_WhenRequestedStopIsStillPending()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0, 1);
        ProcessingGate requesting = harness.Block(0, 0);
        ProcessingGate rolledBack = harness.Block(1, 0);
        rolledBack.SkipCommit = true;
        await harness.DeliverAsync((0, 0), (1, 0));
        await Task.WhenAll(requesting.Started.Task, rolledBack.Started.Task).WaitAsync(Timeout);
        PartitionChannel requestingChannel = harness.GetChannel(0).ShouldNotBeNull();
        PartitionChannel otherChannel = harness.GetChannel(1).ShouldNotBeNull();

        // The state of an accepted stop request that isn't carried out yet
        harness.Consumer.CancelProcessingTokenForTest();

        // The messages of all partitions are consumed again when the client is connected again
        await harness.Consumer.RollbackAsync(requesting.Context!.Envelope.BrokerMessageIdentifier);
        await harness.Consumer.RollbackAsync(rolledBack.Context!.Envelope.BrokerMessageIdentifier);

        // No further message is processed
        requestingChannel.ReadCancellationToken.IsCancellationRequested.ShouldBeTrue();
        otherChannel.ReadCancellationToken.IsCancellationRequested.ShouldBeTrue();
        requesting.Release.TrySetResult(true);
        rolledBack.Release.TrySetResult(true);
        await PollHarness.WaitUntilAsync(() =>
            harness.Logs.Count(log => log.StartsWith("Skipping rollback restart", StringComparison.Ordinal)) == 2);

        harness.GetChannel(0).ShouldBeNull();
        harness.GetChannel(1).ShouldBeNull();
        harness.NativeMutations.ShouldBeEmpty();

        harness.UnsafeCommits.ShouldBeEmpty();
        harness.CommittedOffset(0).ShouldBe(0);
        harness.CommittedOffset(1).ShouldBe(0);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The harness is disposed after the test completes.")]
    public async Task EndChannel_ShouldNotUnregisterReplacement_WhenItsRestartRunsLate(bool independent, int reassignments)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);

        TaskCompletionSource<bool> releaseRestarts = NewSignal();
        harness.BeforeRestart = () => releaseRestarts.Task.Wait(Timeout).ShouldBeTrue();

        PartitionChannel original = harness.GetChannel(0).ShouldNotBeNull();
        List<PartitionChannel> channels = [original];
        await RollbackLastChannelAsync();

        try
        {
            for (int assignment = 0; assignment < reassignments; assignment++)
            {
                Task rebalance = harness.PollAsync(() =>
                {
                    harness.Revoke(0);
                    harness.Assign(0);

                    return null;
                });

                await PollHarness.WaitUntilRevocationWaitsAsync(channels[^1]);
                active.Release.TrySetResult(true);
                await rebalance;

                PartitionChannel assigned = harness.GetChannel(0).ShouldNotBeNull();
                assigned.ShouldNotBeSameAs(channels[^1]);

                channels.Add(assigned);

                if (assignment < reassignments - 1)
                    await RollbackLastChannelAsync();
            }

            releaseRestarts.TrySetResult(true);

            // Logged by the last step of the outdated restarts
            await PollHarness.WaitUntilAsync(() =>
                harness.Logs.Count(log => log.StartsWith("Skipping rollback restart", StringComparison.Ordinal)) == reassignments);

            // Inspect identity as well as progress: removal by key can leave an orphan reader alive
            harness.GetChannel(0).ShouldBeSameAs(channels[^1]);

            await harness.DeliverAsync((0, 0), (0, 1));
            await harness.WaitForCommitAsync(0, 2);

            harness.UnsafeCommits.ShouldBeEmpty();

            // Normal shutdown still removes the registered channel and stops every reader
            await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await harness.WaitUntilChannelsUnregisteredAsync();

            channels.ShouldAllBe(channel => channel.Incarnation!.Dead.IsCompletedSuccessfully);
            harness.Errors.ShouldBeEmpty();
        }
        finally
        {
            releaseRestarts.TrySetResult(true);
            active.Release.TrySetResult(true);
        }

        async Task RollbackLastChannelAsync()
        {
            await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));
            channels[^1].IsEnding.ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Rollback_ShouldNotMutateNewOwnership_WhenRebalanceOvertakesIt(bool reassign)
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
            harness.Revoke(0);

            if (reassign)
                harness.Assign(0);

            return null;
        });

        PartitionChannel? channel = harness.GetChannel(0);
        await harness.Consumer.RollbackAsync(active.Context!.Envelope.BrokerMessageIdentifier);

        harness.Logs.ShouldContain(log => log.StartsWith("Skipping rollback restart", StringComparison.Ordinal));
        harness.NativeMutations.ShouldBeEmpty();
        harness.GetChannel(0).ShouldBeSameAs(channel);

        if (reassign)
        {
            channel.ShouldNotBeNull().IsEnding.ShouldBeFalse();
            await harness.DeliverAsync((0, 0), (0, 1));
            await harness.WaitForCommitAsync(0, 2);
        }

        harness.UnsafeCommits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("pause", false)]
    [InlineData("pause", true)]
    [InlineData("seek", false)]
    [InlineData("seek", true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "All operations complete before disposing the harness.")]
    public async Task Rollback_ShouldSerializeNativeMutationWithRebalance(string boundary, bool reassign)
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();

        TaskCompletionSource<bool> entered = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> revoke = NewSignal();
        TaskCompletionSource<bool> revoking = NewSignal();

        void Hold()
        {
            entered.TrySetResult(true);

            release.Task.Wait(Timeout).ShouldBeTrue();
        }

        if (boundary == "pause")
            harness.BeforePause = Hold;
        else
            harness.BeforeSeek = Hold;

        // Already polling when Pause/Seek is held, since the consume loop takes the assignment lock before each poll
        Task rebalance = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            revoke.Task.Wait(Timeout).ShouldBeTrue();
            revoking.TrySetResult(true);
            harness.Revoke(0);

            if (reassign)
                harness.Assign(0);

            return null;
        });
        await polling.Task.WaitAsync(Timeout);

        Task rollback = Task.Run(async () => await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0)));

        try
        {
            if (boundary == "seek")
            {
                // The seek follows the reader shutdown and the dispatch of the already-polled record
                await active.ReaderStopped.Task.WaitAsync(Timeout);
                active.Release.TrySetResult(true);
            }

            await entered.Task.WaitAsync(Timeout);
            revoke.TrySetResult(true);
            await revoking.Task.WaitAsync(Timeout);

            // The callback cannot change ownership while Pause/Seek is executing under the assignment lock
            rebalance.IsCompleted.ShouldBeFalse();

            release.TrySetResult(true);
            await rollback.WaitAsync(Timeout);

            // The partition is revoked before the channel is restarted
            if (boundary == "pause")
                await PollHarness.WaitUntilRevocationWaitsAsync(channel);

            active.Release.TrySetResult(true);
            await rebalance;

            int mutations = harness.NativeMutations.Count;

            // Either the restart is skipped, and the new assignment resumes the partition paused by the rollback, or it precedes the rebalance
            if (boundary == "pause")
                await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log => log.StartsWith("Skipping rollback restart", StringComparison.Ordinal)));
            else
                await harness.RollbackRestartObserved.Task.WaitAsync(Timeout);

            harness.NativeMutations.Count.ShouldBe(mutations);
            harness.Paused.ShouldBe(boundary == "pause" && !reassign ? [new TopicPartition("topic", 0)] : []);

            if (reassign)
            {
                await harness.DeliverAsync((0, 0), (0, 1));
                await harness.WaitForCommitAsync(0, 2);
            }

            harness.UnsafeCommits.ShouldBeEmpty();
            harness.Errors.ShouldBeEmpty();
        }
        finally
        {
            release.TrySetResult(true);
            revoke.TrySetResult(true);
            active.Release.TrySetResult(true);
            await rollback.WaitAsync(Timeout);
            await rebalance.WaitAsync(Timeout);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_ShouldIgnoreOffsets_WhenConsumerHasStopped(bool ownedOffset)
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);

        KafkaOffset offset = ownedOffset
            ? (KafkaOffset)active.Context!.Envelope.BrokerMessageIdentifier
            : new KafkaOffset("topic", 0, 0);

        await harness.Consumer.StopAsync();
        await harness.Consumer.RollbackAsync(offset);
        await harness.WaitUntilChannelsUnregisteredAsync();

        harness.NativeMutations.ShouldBeEmpty();
        harness.CommittedOffset(0).ShouldBe(0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Shutdown_ShouldDefeatPendingRollbackRestart(bool reconnect, bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await active.Started.Task.WaitAsync(Timeout);

        TaskCompletionSource<bool> releaseRestart = NewSignal();
        harness.BeforeRestart = () => releaseRestart.Task.Wait(Timeout).ShouldBeTrue();
        await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));

        try
        {
            await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

            if (reconnect)
            {
                await harness.StartAsync(0);

                // Two successive transitions must also invalidate the previous lifecycle's continuation
                for (int index = 0; index < 2; index++)
                {
                    await harness.PollAsync(() =>
                    {
                        harness.Revoke(0);
                        harness.Assign(0);

                        return null;
                    });
                }
            }

            releaseRestart.TrySetResult(true);
            await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log => log.StartsWith("Skipping rollback restart", StringComparison.Ordinal)));

            // Only the restart resumes the partition paused by the defeated rollback
            harness.Resumes.ShouldBe(reconnect ? [new TopicPartition("topic", 0)] : []);
            harness.Paused.ShouldBe(reconnect ? [] : [new TopicPartition("topic", 0)]);

            if (reconnect)
            {
                await harness.DeliverAsync((0, 0), (0, 1));
                await harness.WaitForCommitAsync(0, 2);
            }
            else
            {
                harness.CommittedOffset(0).ShouldBe(0);
                harness.GetChannel(0).ShouldBeNull();
            }

            harness.UnsafeCommits.ShouldBeEmpty();
            harness.Errors.ShouldBeEmpty();
        }
        finally
        {
            releaseRestart.TrySetResult(true);
            active.Release.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Shutdown_ShouldNotCommitPastBufferedRecords_WhenPollIsCanceledWhileWriting(bool independent, bool autoCommit)
    {
        await using PollHarness harness = new(independent, backpressure: 2, autoCommit: autoCommit);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.IgnoreCancellation = true; // Subscribers may complete successfully after shutdown is requested
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.PollAsync(() => harness.Record(0, 3));

        Task stop = harness.Consumer.StopAsync().AsTask();
        await active.ReaderStopped.Task.WaitAsync(Timeout);

        // The polling loop stops waiting for room and drops the record, even if the record being processed doesn't complete
        await harness.PollingStopped.WaitAsync(Timeout);
        stop.IsCompleted.ShouldBeFalse();
        active.Release.TrySetResult(true);
        await stop.WaitAsync(Timeout);

        // The buffered records aren't processed anymore
        harness.Completed.Select(delivery => delivery.Offset).ShouldBe([0L]);
        long storedBeforeStop = harness.StoredOffset(0);

        // Simulate the automatic commit timer as well as manual commits before the next assignment
        harness.Client.Commit();

        long replayFrom = harness.CommittedOffset(0);
        await harness.StartAsync(0);

        for (long offset = replayFrom; offset < 4; offset++)
        {
            await harness.DeliverAsync((0, offset));
        }

        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 4);
        harness.Client.Commit();

        storedBeforeStop.ShouldBe(1);
        replayFrom.ShouldBe(1);
        harness.Completed.Select(delivery => delivery.Offset).ShouldBe([0L, 1L, 2L, 3L]);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_ShouldResumeSingleConsumeLoop_WhenNonBlockingStopIsStillPolling(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();

        // The previous consume loop is still inside the native Consume call when the consumer is restarted
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Either the new loop, before its first poll, or the restart of the channel seeks back to the uncommitted record
        await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log => log.StartsWith("Consume loop stopped", StringComparison.Ordinal)));
        await harness.WaitForRestartAsync(0, channel);

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.WaitForCommitAsync(0, 2);

        harness.Logs.Count(log => log.StartsWith("Consume loop stopped", StringComparison.Ordinal)).ShouldBe(1);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task Start_ShouldReadPartitionAssignedByNonBlockingStop_WhenAssignmentIsAppliedAfterStart(bool cooperative)
    {
        await using PollHarness harness = new(true, cooperative);
        await harness.StartAsync(0);

        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> stopped = NewSignal();
        TaskCompletionSource<bool> assigned = NewSignal();
        TaskCompletionSource<bool> restarted = NewSignal();

        harness.BeforeAssignmentApplied = () =>
        {
            assigned.TrySetResult(true);
            restarted.Task.Wait(Timeout);
        };

        // The last poll of the stopping loop accepts a partition, which is applied only after the restart read the assignment
        Task lastPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            stopped.Task.Wait(Timeout);

            if (cooperative)
            {
                harness.Assign(1);
            }
            else
            {
                harness.Revoke(0);
                harness.Assign(0, 1);
            }

            return null;
        });

        await polling.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        stopped.TrySetResult(true);
        await assigned.Task.WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        restarted.TrySetResult(true);
        await lastPoll;
        await harness.WaitUntilRestartedAsync();

        await harness.DeliverAsync((1, 0), (1, 1));
        await harness.WaitForCommitAsync(1, 2);

        harness.Completed.Select(item => (item.Partition, item.Offset)).ShouldBe([(1, 0L), (1, 1L)]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_ShouldReplaceChannelOnlyOnceDrained_WhenNonBlockingStopIsStillDraining(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        active.IgnoreCancellation = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);

        PartitionChannel original = harness.GetChannel(0).ShouldNotBeNull();

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await active.ReaderStopped.Task.WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // The new loop polls, but nothing is read nor sought while the previous processing isn't completed
        await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log => log.StartsWith("Consume loop stopped", StringComparison.Ordinal)));
        await harness.DeliverAsync((0, 1));

        harness.GetChannel(0).ShouldBeSameAs(original);
        harness.Seeks.ShouldBeEmpty();
        harness.Starts.ShouldHaveSingleItem();
        harness.Paused.ShouldBe([new TopicPartition("topic", 0)]);

        active.Release.TrySetResult(true);
        await harness.WaitForRestartAsync(0, original);

        original.Incarnation!.Dead.IsCompleted.ShouldBeTrue();
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.WaitForCommitAsync(0, 2);

        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_ShouldResumeConsumeLoop_WhenNonBlockingStopIsStillCancelingWrite(bool independent)
    {
        await using PollHarness harness = new(independent, backpressure: 1);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();

        // The channel is full: the consume loop waits for room to write the next record
        await harness.DeliverAsync((0, 1));
        await harness.PollAsync(() => harness.Record(0, 2));

        Task barrier = harness.PollAsync(() => null);

        barrier.IsCompleted.ShouldBeFalse();

        // The cancellation callbacks are still running when the consumer is restarted
        TaskCompletionSource<bool> releaseCancellation = NewSignal();
        harness.HoldConsumeLoopCancellation(releaseCancellation.Task);

        try
        {
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releaseCancellation.TrySetResult(true);
        }

        // A new loop polls once the stopping one exited, and the record whose processing was canceled is sought
        await barrier;
        await harness.WaitForRestartAsync(0, channel);

        // The stopping loop might have polled once more, before the new one is started
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Logs.Count(log => log.StartsWith("Starting consume loop", StringComparison.Ordinal)) == 2);

        // Sought again if the new channel is started before the stopping loop drops the record that it was writing
        harness.Seeks.Distinct().ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);
        harness.Logs
            .Where(log => log.StartsWith("Starting consume loop", StringComparison.Ordinal) ||
                          log.StartsWith("Consume loop stopped", StringComparison.Ordinal))
            .Select(log => log[..log.IndexOf(" |", StringComparison.Ordinal)])
            .ShouldBe(["Starting consume loop", "Consume loop stopped", "Starting consume loop"]);

        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L, 1L, 2L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldSeekToFirstUncommittedOffset_WhenBufferedRecordsWereDiscarded(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.IgnoreCancellation = true;
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await active.Started.Task.WaitAsync(Timeout);

        Task stop = harness.Consumer.StopAsync().AsTask();
        await active.ReaderStopped.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await stop.WaitAsync(Timeout);

        harness.CommittedOffset(0).ShouldBe(1);

        // The buffered records were discarded with the channel and the native consumer is already past them
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 1)]);

        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L, 1L, 2L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Restart_ShouldSeekEveryPartitionWithUncommittedRecords_WhenSharingOneChannel()
    {
        await using PollHarness harness = new(false);
        await harness.StartAsync(0, 1);

        ProcessingGate active = harness.Block(0, 0);
        active.IgnoreCancellation = true;
        await harness.DeliverAsync((0, 0), (1, 0), (1, 1), (0, 1));
        await active.Started.Task.WaitAsync(Timeout);

        Task stop = harness.Consumer.StopAsync().AsTask();
        await active.ReaderStopped.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await stop.WaitAsync(Timeout);

        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 1), new TopicPartitionOffset("topic", 1, 0)], true);

        await harness.DeliverAsync((1, 0), (1, 1), (0, 1));
        await harness.WaitForCommitAsync(0, 2);
        await harness.WaitForCommitAsync(1, 2);

        harness.Completed.Where(item => item.Partition == 0).Select(item => item.Offset).ShouldBe([0L, 1L]);
        harness.Completed.Where(item => item.Partition == 1).Select(item => item.Offset).ShouldBe([0L, 1L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The pending poll is released before the harness is disposed")]
    public async Task Restart_ShouldDropRecordPolledByStoppingLoop_WhenChannelWasReplaced(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();

        TaskCompletionSource<bool> recordPolled = NewSignal();
        TaskCompletionSource<bool> releasePoll = NewSignal();
        TaskCompletionSource<bool> releaseRestart = NewSignal();
        harness.BeforeRestart = () => releaseRestart.Task.Wait(Timeout).ShouldBeTrue();
        Task poll = harness.PollAsync(() =>
        {
            recordPolled.TrySetResult(true);
            releasePoll.Task.WaitAsync(Timeout).GetAwaiter().GetResult();

            return harness.Record(0, 5);
        });

        try
        {
            await recordPolled.Task.WaitAsync(Timeout);
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

            // The new consume loop waits for the stopping one, whose pending poll returns once the channel was replaced
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            releaseRestart.TrySetResult(true);
            await PollHarness.WaitUntilAsync(() => harness.GetChannel(0) is { } replacement && replacement != channel);
        }
        finally
        {
            releaseRestart.TrySetResult(true);
            releasePoll.TrySetResult(true);
            await poll.WaitAsync(Timeout);
        }

        await harness.PollAsync(() => null);

        // Sought again, since the record could have been polled before the first seek
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0), new TopicPartitionOffset("topic", 0, 0)]);
        harness.Starts.ShouldBe([new Delivery(0, 0, 1)]);
        harness.Logs.ShouldContain(log => log.StartsWith("Dropping message (topic[0]@5)", StringComparison.Ordinal));

        active.Release.TrySetResult(true);
        await harness.DeliverAsync([.. Enumerable.Range(0, 6).Select(offset => (0, (long)offset))]);
        await harness.WaitForCommitAsync(0, 6);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L, 1L, 2L, 3L, 4L, 5L]);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldNotSeek_WhenAllPolledRecordsAreCommitted(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.WaitForCommitAsync(0, 2);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBeEmpty();

        await harness.DeliverAsync((0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L, 1L, 2L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldNotSeek_WhenEndOfPartitionFollowsCommittedRecords(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.WaitForCommitAsync(0, 2);

        // The end of partition reports the next offset: it's a position, not a record to be consumed again
        await harness.DeliverEndOfPartitionAsync(0, 2);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBeEmpty();

        await harness.DeliverAsync((0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L, 1L, 2L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The revocation is awaited before the harness is disposed")]
    public async Task Restart_ShouldNotSeekRevokedPartition_WhenRevocationOvertakesStop(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();

        Task revoke = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        await PollHarness.WaitUntilRevocationWaitsAsync(channel);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await revoke.WaitAsync(Timeout);

        // The revoked partition replays from its committed offset when it is assigned again
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBeEmpty();

        await harness.PollAsync(() =>
        {
            harness.Assign(0);

            return harness.Record(0, 0);
        });

        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.WaitForCommitAsync(0, 3);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L, 1L, 2L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Restart_ShouldNotSeek_WhenClientIsReconnected()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);

        await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        // The start following a reconnect is the first start on a new native consumer, which resumes from the committed offsets:
        // the offsets polled by the previous native consumer must not be sought
        await harness.RaiseClientInitializedAsync();
        await harness.PollAsync(() => null);

        harness.Seeks.ShouldBeEmpty();

        await harness.PollAsync(() =>
        {
            harness.Assign(0);

            return harness.Record(0, 0);
        });

        await harness.DeliverAsync((0, 1));
        await harness.WaitForCommitAsync(0, 2);

        harness.Seeks.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task RequestStop_ShouldBeIgnored_WhenProcessingFailsAfterReconnection()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);
        IConsumerRequestHandler requestHandler = harness.Consumer.RequestHandler;
        CancellationToken processingToken = requestHandler.ProcessingToken;

        await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        requestHandler.RequestStop(null, processingToken);
        await PollHarness.WaitUntilAsync(() => CountIgnoredRequests() == 1);

        await harness.RaiseClientInitializedAsync().AsTask().WaitAsync(Timeout);
        requestHandler.RequestStop(null, processingToken);
        await PollHarness.WaitUntilAsync(() => CountIgnoredRequests() == 2);

        harness.Consumer.StatusInfo.Status.ShouldNotBe(ConsumerStatus.Stopped);
        await harness.Client.DidNotReceive().DisconnectAsync();

        int CountIgnoredRequests() => harness.Logs.Count(log => log.StartsWith("Ignoring the stop request", StringComparison.Ordinal));
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only by the stop awaited in the test")]
    public async Task RequestStop_ShouldBeIgnored_WhenProcessingFailsWhileConsumerIsBeingStopped()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => !harness.Handled.IsEmpty);
        KafkaOffset offset = harness.Handled.Single();
        IConsumerRequestHandler requestHandler = harness.Consumer.RequestHandler;
        CancellationToken processingToken = requestHandler.ProcessingToken;
        bool isRequestedBeforeCancellation = false;

        // The processing fails before being canceled
        harness.OnLog = message =>
        {
            if (message.StartsWith("Stopping consumer...", StringComparison.Ordinal))
            {
                isRequestedBeforeCancellation = !processingToken.IsCancellationRequested;
                requestHandler.RequestStop(offset, processingToken);
            }
        };

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        harness.OnLog = null;
        isRequestedBeforeCancellation.ShouldBeTrue();
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Logs.Any(log => log.StartsWith("Ignoring the stop request", StringComparison.Ordinal)));
        await harness.Client.DidNotReceive().DisconnectAsync();
    }

    [Fact]
    public async Task RequestStop_ShouldBeIgnored_WhenMessageIsAlreadyRolledBack()
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> started = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (_, _) =>
        {
            started.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await started.Task.WaitAsync(Timeout);
        KafkaOffset offset = harness.Handled.Single();
        IConsumerRequestHandler requestHandler = harness.Consumer.RequestHandler;
        CancellationToken processingToken = requestHandler.ProcessingToken;

        // The message is going to be consumed again
        await harness.Consumer.RollbackAsync(offset);
        requestHandler.RequestStop(offset, processingToken);

        processingToken.IsCancellationRequested.ShouldBeFalse();
        harness.Logs.ShouldContain(log => log.StartsWith("Ignoring the stop request", StringComparison.Ordinal));

        release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);
        await harness.Client.DidNotReceive().DisconnectAsync();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is released before the disposal")]
    public async Task OnPartitionsAssigned_ShouldNotRestartReading_WhenSharedChannelRequestedStop()
    {
        using ManualResetEventSlim releasePoll = new();
        TaskCompletionSource polling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using PollHarness harness = new(independent: false, cooperative: true);

        try
        {
            await harness.StartAsync(0);
            ProcessingGate failing = harness.Block(0, 0);
            failing.SkipCommit = true;
            await harness.DeliverAsync((0, 0), (0, 1));
            await failing.Started.Task.WaitAsync(Timeout);

            // The consume loop is polling when the stop is requested, and the poll returns a new assignment once the reader exited: reading
            // again for the new partition would skip the failed record and commit the next one
            Task assigning = harness.PollAsync(() =>
            {
                polling.TrySetResult();
                releasePoll.Wait(Timeout);
                harness.Assign(1);
                return null;
            });
            await polling.Task.WaitAsync(Timeout);

            // The state of an accepted stop request that isn't carried out yet
            harness.Consumer.CancelProcessingTokenForTest();
            failing.Release.TrySetResult(true);
            await PollHarness.WaitUntilAsync(() => harness.GetChannel(0) == null);
            releasePoll.Set();
            await assigning;

            harness.GetChannel(1).ShouldBeNull();
            harness.UnsafeCommits.ShouldBeEmpty();
        }
        finally
        {
            releasePoll.Set();
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The rollback is awaited before the harness is disposed")]
    public async Task Restart_ShouldNotResumePartitionPausedByRollback_WhenClientIsReconnected()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);

        TaskCompletionSource<bool> releaseRestart = NewSignal();
        harness.BeforeRestart = () => releaseRestart.Task.Wait(Timeout).ShouldBeTrue();
        await harness.Consumer.RollbackAsync(active.Context!.Envelope.BrokerMessageIdentifier);

        try
        {
            await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releaseRestart.TrySetResult(true);
        }

        await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log => log.StartsWith("Skipping rollback restart", StringComparison.Ordinal)));
        harness.Paused.ShouldBe([new TopicPartition("topic", 0)]);

        // The defeated rollback paused the partition on the previous native consumer, while none is paused on the new one
        await harness.RaiseClientInitializedAsync();
        await harness.PollAsync(() => null);

        await harness.PollAsync(() =>
        {
            harness.Assign(0);

            return harness.Record(0, 0);
        });

        await harness.WaitForCommitAsync(0, 1);

        // Not even a later restart resumes it
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Resumes.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldSeekToUserSeekTarget_WhenSeekSkippedUncommittedRecords(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        active.IgnoreCancellation = true; // Or the seek could restart the channel before the stop
        await harness.DeliverAsync((0, 0), (0, 1));
        await active.Started.Task.WaitAsync(Timeout);

        // The uncommitted records are skipped on purpose: the restart must not seek back to them
        harness.Consumer.Seek(new TopicPartitionOffset("topic", 0, 10));

        Task stop = harness.Consumer.StopAsync().AsTask();
        active.Release.TrySetResult(true);
        await stop.WaitAsync(Timeout);
        await harness.StartAgainAsync();

        // The number of seeks depends on whether the channel is started by its restart or by the consume loop
        harness.Seeks.Count.ShouldBeGreaterThan(1);
        harness.Seeks.ShouldAllBe(offset => offset == new TopicPartitionOffset("topic", 0, 10));

        await harness.DeliverAsync((0, 10), (0, 11));
        await harness.WaitForCommitAsync(0, 12);

        harness.Completed.Select(item => item.Offset).ShouldBe([10L, 11L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Restart_ShouldNotSeek_WhenUserSoughtToSpecialOffset(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0), (0, 1));
        await active.Started.Task.WaitAsync(Timeout);

        // The actual position is unknown until a record is polled: the restart keeps the position set by the user seek
        await Task.Run(() => harness.Consumer.Seek(new TopicPartitionOffset("topic", 0, Offset.End))).WaitAsync(Timeout);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, Offset.End)]);

        await harness.DeliverAsync((0, 20));
        await harness.WaitForCommitAsync(0, 21);

        harness.Completed.Select(item => item.Offset).ShouldBe([20L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldSeekToRecord_WhenStoringItsOffsetFailed(bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate active = harness.Block(0, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);

        IBrokerMessageIdentifier offset = active.Context!.Envelope.BrokerMessageIdentifier;
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);

        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(offset).AsTask());

        harness.BeforeStore = null;
        active.Release.TrySetResult(true);

        // The record whose offset couldn't be stored isn't committed and must be consumed again
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);

        await harness.DeliverAsync((0, 0));
        await harness.WaitForCommitAsync(0, 1);

        harness.Completed.Select(item => item.Offset).ShouldBe([0L]);
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldHaveSingleItem().ShouldStartWith("HarnessConsumer commit failed");
    }

    [Fact]
    public async Task RequestedStop_ShouldPreventWaitingPartitionsFromProcessing_WhenParallelismIsLimited()
    {
        await using PollHarness harness = new(backpressure: 1, parallelism: 1);
        await harness.StartAsync(0, 1);
        ProcessingGate failing = harness.Block(0, 0);
        failing.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await failing.Started.Task.WaitAsync(Timeout);

        // The other reader took its first record, to make room for the second one, and waits for the only processing slot
        await harness.DeliverAsync((1, 0), (1, 1));
        PartitionChannel waitingChannel = harness.GetChannel(1).ShouldNotBeNull();

        // The state of an accepted stop request that isn't carried out yet
        harness.Consumer.CancelProcessingTokenForTest();
        failing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => waitingChannel.Incarnation!.Dead.IsCompleted);

        harness.Starts.ShouldHaveSingleItem().Partition.ShouldBe(0);

        harness.CommittedOffset(0).ShouldBe(0);
        harness.CommittedOffset(1).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullBuffers_ShouldStopAndReplayWithoutSkippingUnfinishedRecords(bool rollback)
    {
        await using PollHarness harness = new(backpressure: 1, parallelism: 1);
        await harness.StartAsync(0, 1, 2);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0).ShouldNotBeNull();

        // Two other readers now wait for the only processing slot
        await harness.DeliverAsync((1, 0), (2, 0), (0, 1));
        await harness.PollAsync(() => harness.Record(0, 2));

        Task barrier = harness.PollAsync(() => null);

        barrier.IsCompleted.ShouldBeFalse();

        if (rollback)
        {
            await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));
            await active.ReaderStopped.Task.WaitAsync(Timeout);
            active.Release.TrySetResult(true);
            await barrier.WaitAsync(Timeout);
            await harness.WaitForRestartAsync(0, channel);
        }
        else
        {
            await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

            harness.CommittedOffset(0).ShouldBe(0);

            await harness.StartAsync(0, 1, 2);
        }

        await barrier.WaitAsync(Timeout);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2), (1, 0), (2, 0));
        await harness.WaitForCommitAsync(0, 3);
        await harness.WaitForCommitAsync(1, 1);
        await harness.WaitForCommitAsync(2, 1);

        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks are awaited before the harness is disposed.")]
    public async Task CooperativeRebalance_ShouldPreserveOrReplayRetainedRecords_WhenSharingOneChannel()
    {
        await using PollHarness harness = new(false, true);
        await harness.StartAsync(0, 1);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (1, 0), (1, 1), (1, 2));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(1).ShouldNotBeNull();

        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        await active.ReaderStopped.Task.WaitAsync(Timeout);
        active.Release.TrySetResult(true);
        await rebalance;
        await harness.WaitForRestartAsync(1, channel);

        // A retained partition receives no new assignment callback: its records are sought
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 1, 0)]);
        harness.Paused.ShouldNotContain(new TopicPartition("topic", 1));

        await harness.DeliverAsync((1, 0), (1, 1), (1, 2), (1, 3));
        await harness.WaitForCommitAsync(1, 4);

        harness.Completed.Where(item => item.Partition == 1).Select(item => item.Offset).ShouldBe([0L, 1L, 2L, 3L]);
        harness.UnsafeCommits.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "All operations complete before disposing the harness.")]
    public async Task CooperativeRebalance_ShouldRestartRetainedPartitions_WhenRollbackRestartOfSharedChannelIsPending()
    {
        await using PollHarness harness = new(false, true);
        await harness.StartAsync(0, 1);

        ProcessingGate active = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0), (1, 0));
        await active.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(1).ShouldNotBeNull();

        TaskCompletionSource<bool> releaseRestart = NewSignal();
        harness.BeforeRestart = () => releaseRestart.Task.Wait(Timeout).ShouldBeTrue();
        await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));
        active.Release.TrySetResult(true);

        try
        {
            await harness.PollAsync(() =>
            {
                harness.Revoke(0);

                return null;
            });

            harness.GetChannel(1).ShouldBeSameAs(channel);
            harness.Seeks.ShouldBeEmpty();
        }
        finally
        {
            releaseRestart.TrySetResult(true);
        }

        await harness.WaitForRestartAsync(1, channel);

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 1, 0)]);
        harness.Resumes.ShouldBe([new TopicPartition("topic", 1)]);

        await harness.DeliverAsync((1, 0), (1, 1));
        await harness.WaitForCommitAsync(1, 2);

        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, "rebalance", false, true)]
    [InlineData(false, "rebalance", false, false)]
    [InlineData(true, "rebalance", false, true)]
    [InlineData(true, "rebalance", false, false)]
    [InlineData(false, "shutdown", false, true)]
    [InlineData(false, "shutdown", false, false)]
    [InlineData(true, "shutdown", false, true)]
    [InlineData(true, "shutdown", false, false)]
    [InlineData(false, "reconnect", false, true)]
    [InlineData(false, "reconnect", false, false)]
    [InlineData(true, "reconnect", false, true)]
    [InlineData(true, "reconnect", false, false)]
    [InlineData(false, "rebalance", true, true)]
    [InlineData(false, "rebalance", true, false)]
    [InlineData(false, "reconnect", true, true)]
    [InlineData(false, "reconnect", true, false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The stream reader is awaited before sequence disposal.")]
    public async Task SequenceCleanup_ShouldNotAffectReplacement_WhenOldPartialSequenceFinishesLate(bool unbounded, string transition, bool commit, bool independent)
    {
        await using PollHarness harness = new(independent);
        await harness.StartAsync(0);

        ProcessingGate first = harness.Block(0, 0);
        first.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await first.Started.Task.WaitAsync(Timeout);
        _output.WriteLine("Original record is blocked; constructing the partial sequence.");

        ConsumerPipelineContext original = first.Context!;
        InboundEnvelope envelope = new(original.Envelope, new object());
        using ConsumerPipelineContext services = ConsumerPipelineContextHelper.CreateSubstitute();
        using ConsumerPipelineContext context = new(envelope, harness.Consumer, original.SequenceStore, [], services.ServiceProvider);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        context.TransactionManager = transaction;

        using Sequence sequence = unbounded ? new UnboundedSequence("partial", context) : new BatchSequence("partial", context);
        context.SetSequence(sequence, true);
        await context.SequenceStore.AddAsync(sequence);

        TaskCompletionSource<bool> received = NewSignal();
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        Task reading = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope item in stream)
                {
                    item.BrokerMessageIdentifier.ShouldBe(envelope.BrokerMessageIdentifier);

                    received.TrySetResult(true);
                }
            }
            catch (OperationCanceledException)
            {
                // Aborting the real sequence ends the pending stream enumeration
            }
        });

        context.ProcessingTask = reading;

        TaskCompletionSource<bool> cleanupEntered = NewSignal();
        TaskCompletionSource<bool> releaseCleanup = NewSignal();
        Task? cleanup = null;
        Exception? failure = null;

        try
        {
            await sequence.AddAsync(envelope, true).WaitAsync(Timeout);
            await received.Task.WaitAsync(Timeout);

            sequence.Length.ShouldBe(1);
            sequence.IsPending.ShouldBeTrue();

            first.Release.TrySetResult(true);
            transaction.Aborting.AddHandler(async _ =>
            {
                cleanupEntered.TrySetResult(true);
                await releaseCleanup.Task.WaitAsync(Timeout);
            });

            cleanup = sequence.AbortAsync(commit ? SequenceAbortReason.IncompleteSequence : SequenceAbortReason.ConsumerAborted);

            if (unbounded)
            {
                // The unbounded sequence leaves the transaction to the pipelines of its messages: its abort completes without touching it,
                // so it can't affect the replacement either
                await cleanup.WaitAsync(Timeout);
                cleanupEntered.Task.IsCompleted.ShouldBeFalse();
                _output.WriteLine("Unbounded sequence abort completed without touching the transaction.");
            }
            else
            {
                await cleanupEntered.Task.WaitAsync(Timeout);
                _output.WriteLine("Sequence abort reached the transaction gate.");
            }

            if (transition == "rebalance")
            {
                for (int index = 0; index < 2; index++)
                {
                    await harness.PollAsync(() =>
                    {
                        harness.Revoke(0);
                        harness.Assign(0);

                        return null;
                    });
                }
            }
            else
            {
                await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

                if (transition == "reconnect")
                    await harness.StartAsync(0);
                else
                    await harness.WaitUntilChannelsUnregisteredAsync();
            }

            _output.WriteLine("Ownership transition completed.");

            // The restart seeks back to the record discarded by the stop
            TopicPartitionOffset[] transitionSeeks = transition == "reconnect" ? [new TopicPartitionOffset("topic", 0, 0)] : [];
            harness.Seeks.ShouldBe(transitionSeeks);

            PartitionChannel? replacement = harness.GetChannel(0);
            releaseCleanup.TrySetResult(true);
            await cleanup.WaitAsync(Timeout);
            await reading.WaitAsync(Timeout);

            // The first message's own pipeline rolls it back late instead (see RollbackStopCancellationAsync)
            if (unbounded)
                await transaction.RollbackAsync(new OperationCanceledException(), stopConsuming: false).WaitAsync(Timeout);
            _output.WriteLine(
                $"Cleanup evidence: transition={transition}, unbounded={unbounded}, commit={commit}, " +
                $"committed={harness.CommittedOffset(0)}, seeks={string.Join(", ", harness.Seeks)}, " +
                $"resumes={string.Join(", ", harness.Resumes)}, replacement={replacement?.Id}, current={harness.GetChannel(0)?.Id}");

            harness.Seeks.ShouldBe(transitionSeeks, false, "Old sequence cleanup must not seek the replacement assignment");
            harness.Resumes.ShouldBeEmpty();
            harness.CommittedOffset(0).ShouldBe(0, "The partial old batch was never successfully handled");
            harness.GetChannel(0).ShouldBeSameAs(replacement);

            if (transition != "shutdown")
            {
                await harness.DeliverAsync((0, 0), (0, 1));
                await harness.WaitForCommitAsync(0, 2);
            }

            harness.UnsafeCommits.ShouldBeEmpty();
        }
        catch (Exception exception)
        {
            failure = exception;
            _output.WriteLine($"Sequence test failure before fixture disposal: {exception}");
            _output.WriteLine($"Broker state: committed={harness.CommittedOffset(0)}, seeks={string.Join(", ", harness.Seeks)}");

            throw;
        }
        finally
        {
            first.Release.TrySetResult(true);
            releaseCleanup.TrySetResult(true);

            try
            {
                await (cleanup ?? sequence.AbortAsync(SequenceAbortReason.ConsumerAborted)).WaitAsync(Timeout);
                await reading.WaitAsync(Timeout);
            }
            catch (Exception cleanupException) when (failure != null)
            {
                _output.WriteLine($"Additional sequence cleanup failure: {cleanupException}");
            }
        }
    }

    [Theory]
    [InlineData("rebalance")]
    [InlineData("shutdown")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The stream reader is awaited before sequence disposal.")]
    public async Task StopReading_ShouldAwaitSequence_WhenHandledRecordStartsItWhileStopping(string transition)
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate first = harness.Block(0, 0);
        first.SkipCommit = true;
        first.IgnoreCancellation = true;
        await harness.DeliverAsync((0, 0));
        await first.Started.Task.WaitAsync(Timeout);

        Task stopping = transition == "rebalance"
            ? harness.PollAsync(() =>
            {
                harness.Revoke(0);

                return null;
            })
            : harness.Consumer.StopAsync().AsTask();

        // The channel is already ending: start a batch as the handled record might (e.g., the first one of an assignment)
        await first.ReaderStopped.Task.WaitAsync(Timeout);

        ConsumerPipelineContext original = first.Context!;
        InboundEnvelope envelope = new(original.Envelope, new object());
        using ConsumerPipelineContext services = ConsumerPipelineContextHelper.CreateSubstitute();
        using ConsumerPipelineContext context = new(envelope, harness.Consumer, original.SequenceStore, [], services.ServiceProvider);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        context.TransactionManager = transaction;

        using BatchSequence sequence = new("late", context);
        context.SetSequence(sequence, true);
        await context.SequenceStore.AddAsync(sequence);

        TaskCompletionSource<bool> received = NewSignal();
        TaskCompletionSource<bool> enumerationEnded = NewSignal();
        TaskCompletionSource<bool> releaseProcessing = NewSignal();
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        Task processing = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope item in stream)
                {
                    item.BrokerMessageIdentifier.ShouldBe(envelope.BrokerMessageIdentifier);

                    received.TrySetResult(true);
                }
            }
            catch (OperationCanceledException)
            {
                // Aborting the sequence ends the pending stream enumeration
            }

            // Keep processing after the abort, like a subscriber still handling the messages it already pulled
            enumerationEnded.TrySetResult(true);
            await releaseProcessing.Task.WaitAsync(Timeout);
        });

        context.ProcessingTask = processing;

        try
        {
            await sequence.AddAsync(envelope, true).WaitAsync(Timeout);
            await received.Task.WaitAsync(Timeout);

            // The handler returns and the read loop exits, aborting the batch
            first.Release.TrySetResult(true);
            await enumerationEnded.Task.WaitAsync(Timeout);

            // Give a premature stop the time to complete
            await Task.Delay(100);

            stopping.IsCompleted.ShouldBeFalse();

            releaseProcessing.TrySetResult(true);
            await stopping.WaitAsync(Timeout);

            sequence.IsAborted.ShouldBeTrue();
            sequence.AbortReason.ShouldBe(SequenceAbortReason.ConsumerAborted);
            harness.CommittedOffset(0).ShouldBe(0);
            harness.Seeks.ShouldBeEmpty();
            harness.Errors.ShouldBeEmpty();
        }
        finally
        {
            first.Release.TrySetResult(true);
            releaseProcessing.TrySetResult(true);
            await processing.WaitAsync(Timeout);
        }
    }

    [Theory]
    [InlineData("rebalance")]
    [InlineData("reconnect")]
    [InlineData("current")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "All operations complete before disposing the harness.")]
    public async Task TransactionRollback_ShouldStopOnlyItsOriginalLifetime(string transition)
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate first = harness.Block(0, 0);
        first.SkipCommit = true;
        await harness.DeliverAsync((0, 0));
        await first.Started.Task.WaitAsync(Timeout);

        using ConsumerPipelineContext context = first.Context!.Clone();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        TaskCompletionSource<bool> entered = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        transaction.Aborting.AddHandler(async _ =>
        {
            entered.TrySetResult(true);
            await release.Task.WaitAsync(Timeout);
        });

        Task rollback = transaction.RollbackAsync(null);

        try
        {
            await entered.Task.WaitAsync(Timeout);
            first.Release.TrySetResult(true);

            if (transition == "rebalance")
            {
                await harness.PollAsync(() =>
                {
                    harness.Revoke(0);
                    harness.Assign(0);

                    return null;
                });
            }
            else if (transition == "reconnect")
            {
                await harness.Consumer.StopAsync();
                await harness.StartAsync(0);
            }

            // The restart seeks back to the record discarded by the stop
            TopicPartitionOffset[] transitionSeeks = transition == "reconnect" ? [new TopicPartitionOffset("topic", 0, 0)] : [];
            harness.Seeks.ShouldBe(transitionSeeks);

            release.TrySetResult(true);
            await rollback.WaitAsync(Timeout);

            if (transition == "current")
            {
                await PollHarness.WaitUntilAsync(() => harness.GetChannel(0) == null);

                harness.GetChannel(0).ShouldBeNull();
            }
            else
            {
                await harness.DeliverAsync((0, 0), (0, 1));
                await harness.WaitForCommitAsync(0, 2);
            }

            harness.Seeks.ShouldBe(transitionSeeks, false, "The old transaction rollback must not seek");
            harness.UnsafeCommits.ShouldBeEmpty();
            harness.Errors.ShouldBeEmpty();
        }
        finally
        {
            first.Release.TrySetResult(true);
            release.TrySetResult(true);
            await rollback.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task TransactionRollback_ShouldNotWaitForBlockingStop_WhenItsProcessingIsAwaitedByThatStop()
    {
        await using PollHarness harness = new();
        await harness.StartAsync(0);

        ProcessingGate first = harness.Block(0, 0);
        first.SkipCommit = true;
        first.IgnoreCancellation = true;
        await harness.DeliverAsync((0, 0));
        await first.Started.Task.WaitAsync(Timeout);

        using ConsumerPipelineContext context = first.Context!.Clone();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        // The blocking stop waits for the processing, which completes only after rolling back its transaction and stopping the
        // consumer, as the error policies do when the processing fails
        Task stopping = harness.Consumer.StopAsync().AsTask();
        await first.ReaderStopped.Task.WaitAsync(Timeout);
        Task rollback = transaction.RollbackAsync(new InvalidOperationException("Processing failed."));

        try
        {
            await Task.WhenAny(rollback, Task.Delay(TimeSpan.FromSeconds(2))).WaitAsync(Timeout);

            rollback.IsCompletedSuccessfully.ShouldBeTrue();
        }
        finally
        {
            first.Release.TrySetResult(true);
            await Task.WhenAll(stopping, rollback).WaitAsync(Timeout);
        }

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        harness.Seeks.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Local", Justification = "Epoch is used by record equality in assignment assertions.")]
    private sealed record Delivery(int Partition, long Offset, int Epoch);

    private sealed class HarnessConsumer : KafkaConsumer
    {
        public HarnessConsumer(
            IConfluentConsumerWrapper client,
            KafkaConsumerConfiguration configuration,
            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors,
            ISilverbackLogger<KafkaConsumer> logger,
            IServiceProvider? serviceProvider = null)
            : base(
                "consumer",
                client,
                configuration,
                behaviors,
                Substitute.For<IBrokerClientCallbacksInvoker>(),
                Substitute.For<IKafkaOffsetStoreFactory>(),
                serviceProvider ?? ServiceProviderHelper.GetSubstitute(),
                logger)
        {
        }

        public void CancelProcessingTokenForTest() => CancelProcessingToken();
    }

    private sealed class ProcessingGate
    {
        public TaskCompletionSource<bool> Started { get; } = NewSignal();

        public TaskCompletionSource<bool> ReaderStopped { get; } = NewSignal();

        public TaskCompletionSource<bool> Release { get; } = NewSignal();

        public ConsumerPipelineContext? Context { get; set; }

        public bool SkipCommit { get; set; }

        public bool IgnoreCancellation { get; set; }
    }

    // Only the native client is scripted. KafkaConsumer, its polling loop, channels, and commit/rollback code are real.
    // Scripted callbacks execute synchronously on the thread calling Consume, as the Confluent client does.
    private sealed class PollHarness : IAsyncDisposable, IConsumerBehavior, ISilverbackLogger<KafkaConsumer>, ILogger
    {
        private readonly ScriptedPolls _polls = new();

        private readonly ScriptedPositions _positions = new();

        private readonly ConcurrentDictionary<(int Partition, long Offset), ProcessingGate> _blocked = new();

        private readonly ConcurrentBag<ProcessingGate> _gates = [];

        private readonly ConcurrentDictionary<int, int> _epochs = new();

        private readonly ConcurrentDictionary<int, long> _stored = new();

        private readonly ConcurrentDictionary<int, long> _committed = new();

        private readonly ConcurrentDictionary<(int Partition, long Offset), byte> _completed = new();

        private readonly ConcurrentDictionary<TopicPartition, byte> _paused = new();

        private readonly bool _cooperative;

        private readonly ServiceProvider? _serviceProvider;

        [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
        public PollHarness(
            bool independent = true,
            bool cooperative = false,
            int backpressure = 8,
            int parallelism = 100,
            bool autoCommit = false,
            bool batchPipeline = false,
            TimeSpan? batchMaxWaitTime = null)
        {
            _cooperative = cooperative;

            Client = Substitute.For<IConfluentConsumerWrapper>();
            Client.Initializing.Returns(new AsyncEvent<BrokerClient>());
            Client.Initialized.Returns(new AsyncEvent<BrokerClient>());
            Client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
            Client.Status.Returns(ClientStatus.Initialized);
            Client.DisconnectAsync().Returns(_ => RaiseClientDisconnectingAsync(Disconnected));
            Client.ReconnectAsync().Returns(_ => RaiseClientDisconnectingAsync(Reconnected));
            Client.Assignment.Returns(_ => throw new InvalidOperationException("The native assignment must not be read."));
            Client.Consume(Arg.Any<TimeSpan>()).Returns(call => _positions.Track(_polls.Consume(call.Arg<TimeSpan>())));
            Client.GetPosition(Arg.Any<TopicPartition>()).Returns(call => _positions.Get(call.Arg<TopicPartition>()));
            Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>()))
                .Do(call => _positions.Reset(call.Arg<TopicPartitionOffset>().TopicPartition));

            Client.When(client => client.StoreOffset(Arg.Any<TopicPartitionOffset>())).Do(call =>
            {
                TopicPartitionOffset offset = call.Arg<TopicPartitionOffset>();
                BeforeStore?.Invoke(offset);
                _stored[offset.Partition.Value] = offset.Offset.Value;

                for (long earlier = 0; earlier < offset.Offset.Value; earlier++)
                {
                    if (!_completed.ContainsKey((offset.Partition.Value, earlier)))
                        UnsafeStores.Enqueue(offset);
                }
            });

            Client.When(client => client.Commit()).Do(_ =>
            {
                foreach ((int partition, long offset) in _stored)
                {
                    for (long earlier = 0; earlier < offset; earlier++)
                    {
                        if (!_completed.ContainsKey((partition, earlier)))
                            UnsafeCommits.Enqueue(new TopicPartitionOffset("topic", partition, offset));
                    }

                    _committed[partition] = offset;
                }
            });

            Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(call =>
            {
                BeforeSeek?.Invoke();
                Seeks.Enqueue(call.Arg<TopicPartitionOffset>());
                NativeMutations.Enqueue("seek");
            });

            Client.When(client => client.Pause(Arg.Any<IEnumerable<TopicPartition>>())).Do(call =>
            {
                BeforePause?.Invoke();

                foreach (TopicPartition partition in call.Arg<IEnumerable<TopicPartition>>())
                {
                    _paused[partition] = 0;
                }

                if (call.Arg<IEnumerable<TopicPartition>>().Any())
                    NativeMutations.Enqueue("pause");
            });

            Client.When(client => client.Resume(Arg.Any<IEnumerable<TopicPartition>>())).Do(call =>
            {
                foreach (TopicPartition partition in call.Arg<IEnumerable<TopicPartition>>())
                {
                    _paused.TryRemove(partition, out _);
                    Resumes.Enqueue(partition);
                    NativeMutations.Enqueue("resume");
                }

                RollbackRestartObserved.TrySetResult(true);
            });

            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            behaviors.GetBehaviorsList().Returns([this]);

            if (batchPipeline)
            {
                ServiceCollection services = new();
                services
                    .AddLogging()
                    .AddSilverback()
                    .WithConnectionToMessageBroker(options => options.AddKafka())
                    .AddDelegateSubscriber<IAsyncEnumerable<IInboundEnvelope<string>>>(HandleBatchAsync);

                services.AddSingleton<IBrokerBehavior>(this);
                _serviceProvider = services.BuildServiceProvider();
                behaviors = _serviceProvider.GetRequiredService<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            }

            Consumer = new HarnessConsumer(
                Client,
                new KafkaConsumerConfiguration
                {
                    GroupId = "tests",
                    EnableAutoRecovery = false,
                    EnableAutoCommit = autoCommit,
                    CommitOffsetEach = 1,
                    ProcessPartitionsIndependently = independent,
                    BackpressureLimit = backpressure,
                    MaxDegreeOfParallelism = independent ? parallelism : 1,
                    PollingTimeout = TimeSpan.FromMilliseconds(10),
                    PartitionAssignmentStrategy = cooperative ? PartitionAssignmentStrategy.CooperativeSticky : null,
                    Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
                    [
                        new KafkaConsumerEndpointConfiguration
                        {
                            Batch = new BatchSettings { Size = 10, MaxWaitTime = batchMaxWaitTime },
                            Deserializer = new JsonMessageDeserializer<string>(),
                            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>([new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)])
                        }
                    ])
                },
                behaviors,
                this,
                _serviceProvider);
        }

        public HarnessConsumer Consumer { get; }

        public ConsumerChannelsManager Channels =>
            (ConsumerChannelsManager)typeof(KafkaConsumer).GetField("_channelsManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Consumer)!;

        public Task PollingStopped =>
            ((ConsumeLoopHandler)typeof(KafkaConsumer).GetField("_consumeLoopHandler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Consumer)!).Stopping;

        public ConcurrentQueue<int> CompletedBatchSizes { get; } = new();

        public ConcurrentQueue<string> NativeMutations { get; } = new();

        public IConfluentConsumerWrapper Client { get; }

        // The partitions assigned to the scripted native client, which the consumer must not read
        public IReadOnlyList<TopicPartition> NativeAssignment { get; private set; } = [];

        public ConcurrentQueue<Delivery> Starts { get; } = new();

        public ConcurrentQueue<Delivery> Completed { get; } = new();

        public ConcurrentQueue<TopicPartitionOffset> UnsafeCommits { get; } = new();

        public ConcurrentQueue<TopicPartitionOffset> UnsafeStores { get; } = new();

        public ConcurrentQueue<TopicPartitionOffset> Seeks { get; } = new();

        public ConcurrentQueue<TopicPartition> Resumes { get; } = new();

        // The native pause state, which the scripted rebalances don't reset. The scripted polls still return the records of a
        // paused partition: the tests assert that it isn't left paused.
        public IReadOnlyCollection<TopicPartition> Paused => [.. _paused.Keys];

        public ConcurrentQueue<string> Errors { get; } = new();

        public ConcurrentQueue<string> Logs { get; } = new();

        // Completed by the first skipped rollback restart or native resume, including the one issued by a restart or a new
        // assignment: after those, wait for the expected log instead
        public TaskCompletionSource<bool> RollbackRestartObserved { get; } = NewSignal();

        public TaskCompletionSource<bool> Disconnected { get; } = NewSignal();

        public TaskCompletionSource<bool> Reconnected { get; } = NewSignal();

        public int SortIndex => 0;

        public ILogger InnerLogger => this;

        // Invoked with the message by the thread logging it
        public Action<string>? OnLog { get; set; }

        // Runs before a restart waits for the processing of the ended channel
        public Action? BeforeRestart { get; set; }

        // Runs after the assignment callback returned, before the assignment is applied, like Confluent.Kafka does
        public Action? BeforeAssignmentApplied { get; set; }

        public Action? AfterConsume { get; set; }

        public Action? BeforePause { get; set; }

        public Action? BeforeSeek { get; set; }

        public Action<TopicPartitionOffset>? BeforeStore { get; set; }

        // Awaited by the subscriber once the batch is completed
        public Func<Task>? AfterBatchEnumerated { get; set; }

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            using CancellationTokenSource timeout = new(Timeout);

            while (!condition())
            {
                await Task.Delay(1, timeout.Token);
            }
        }

        // The revocation interrupts the delays right before waiting for the processing
        public static Task WaitUntilRevocationWaitsAsync(PartitionChannel channel) =>
            WaitUntilAsync(() => channel.Incarnation.ShouldNotBeNull().DelaysCancellationToken.IsCancellationRequested);

        public PartitionChannel? GetChannel(int partition)
        {
            ConcurrentDictionary<TopicPartition, PartitionChannel> channels =
                (ConcurrentDictionary<TopicPartition, PartitionChannel>)typeof(ConsumerChannelsManager)
                    .GetField("_channels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Channels)!;

            return channels.GetValueOrDefault(
                Consumer.Configuration.ProcessPartitionsIndependently
                    ? new TopicPartition("topic", partition)
                    : new TopicPartition("single", Partition.Any));
        }

        // Starts the stopped consumer again
        public async Task StartAgainAsync()
        {
            // The loop being stopped might still poll once
            int loopsCount = CountConsumeLoops();
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await WaitUntilAsync(() => CountConsumeLoops() > loopsCount);
            await WaitUntilRestartedAsync();
        }

        // The blocking stop waits for the processing of the ended channels, but not for their restart, which unregisters them
        public Task WaitUntilChannelsUnregisteredAsync() => WaitUntilAsync(() => Channels.GetRegisteredChannels().Count == 0);

        // Every ended channel is replaced, either by its restart or by the new consume loop, and the seeks are followed by another poll
        public async Task WaitUntilRestartedAsync()
        {
            await WaitUntilAsync(() => Channels.GetRegisteredChannels().All(channel => !channel.IsEnding));

            // The ended channel is unregistered and replaced while holding the lock that this call waits for
            Consumer.GetStorableOffsets([], false).ShouldBeEmpty();

            await PollAsync(() => null);
        }

        // Waits until the ended channel is replaced. The records delivered afterwards are polled after its seek.
        public async Task<PartitionChannel> WaitForRestartAsync(int partition, PartitionChannel endedChannel)
        {
            PartitionChannel? channel = null;
            await WaitUntilAsync(() => (channel = GetChannel(partition)) != null && channel != endedChannel);
            await PollAsync(() => null);

            return channel.ShouldNotBeNull();
        }

        public async ValueTask RaiseClientInitializedAsync()
        {
            BrokerClient client = Substitute.For<BrokerClient>("client", TimeProvider.System, Substitute.For<ISilverbackLogger>());
            await Client.Initializing.InvokeAsync(client);
            await Client.Initialized.InvokeAsync(client);
        }

        public async Task StartAsync(params int[] partitions)
        {
            await Consumer.StartAsync();
            await PollAsync(() =>
            {
                Assign(partitions);

                return null;
            });
        }

        public ProcessingGate Block(int partition, long offset)
        {
            ProcessingGate gate = new();
            _blocked[(partition, offset)] = gate;
            _gates.Add(gate);

            return gate;
        }

        public Task StopPollingAsync() =>
            ((ConsumeLoopHandler)typeof(KafkaConsumer)
                .GetField("_consumeLoopHandler", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Consumer)!).StopAsync();

        // Keeps the cancellation of the current consume loop pending, as if its callbacks were still running
        public void HoldConsumeLoopCancellation(Task release)
        {
            ConsumeLoopHandler consumeLoopHandler = (ConsumeLoopHandler)typeof(KafkaConsumer)
                .GetField("_consumeLoopHandler", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Consumer)!;
            CancellationTokenSource cancellationTokenSource = (CancellationTokenSource)typeof(ConsumeLoopHandler)
                .GetField("_cancellationTokenSource", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(consumeLoopHandler)!;

            cancellationTokenSource.Token.Register(() => release.Wait(Timeout));
        }

        public Task PollAsync(Func<ConsumeResult<byte[]?, byte[]?>?> poll)
        {
            TaskCompletionSource<bool> done = NewSignal();
            _polls.Add(() =>
            {
                try
                {
                    ConsumeResult<byte[]?, byte[]?>? record = poll();
                    done.TrySetResult(true);

                    return record;
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);

                    throw;
                }
            });

            return done.Task.WaitAsync(Timeout);
        }

        public async Task DeliverAsync(params (int Partition, long Offset)[] records)
        {
            foreach ((int partition, long offset) in records)
            {
                await PollAsync(() => Record(partition, offset));
            }

            // The next native Consume cannot execute until the previous returned record has been enqueued
            await PollAsync(() => null);
        }

        public async Task DeliverEndOfPartitionAsync(int partition, long offset)
        {
            await PollAsync(() => new ConsumeResult<byte[]?, byte[]?>
            {
                IsPartitionEOF = true,
                TopicPartitionOffset = new TopicPartitionOffset("topic", partition, offset)
            });

            // The next native Consume cannot execute until the previous returned result has been enqueued
            await PollAsync(() => null);
        }

        public int Assign(params int[] partitions) =>
            AssignOffsets([.. partitions.Select(partition => new TopicPartitionOffset("topic", partition, CommittedOffset(partition)))]);

        public int AssignOffsets(IReadOnlyCollection<TopicPartitionOffset> offsets)
        {
            IReadOnlyCollection<TopicPartitionOffset> accepted = Consumer.OnPartitionsAssigned(offsets);

            // Like Confluent.Kafka, which rejects a changed cooperative assignment
            HashSet<TopicPartition> acceptedPartitions = [.. accepted.Select(offset => offset.TopicPartition)];
            bool changed = accepted.Count != offsets.Count ||
                           !acceptedPartitions.SetEquals(offsets.Select(offset => offset.TopicPartition));

            if (_cooperative && changed)
                throw new InvalidOperationException("The cooperative assignment must be returned unchanged.");

            BeforeAssignmentApplied?.Invoke();

            foreach (TopicPartitionOffset offset in accepted)
            {
                _epochs.AddOrUpdate(offset.Partition.Value, 1, (_, epoch) => epoch + 1);
            }

            NativeAssignment = _cooperative
                ? [.. NativeAssignment.Concat(accepted.Select(offset => offset.TopicPartition)).Distinct()]
                : [.. accepted.Select(offset => offset.TopicPartition)];

            return accepted.Count;
        }

        public void Revoke(params int[] partitions)
        {
            Consumer.OnPartitionsRevoked([.. partitions.Select(partition => new TopicPartitionOffset("topic", partition, CommittedOffset(partition)))]);

            // Like Confluent.Kafka, which unassigns every partition with the eager protocol
            NativeAssignment = _cooperative
                ? [.. NativeAssignment.Where(partition => !partitions.Contains(partition.Partition.Value))]
                : [];
        }

        public ConsumeResult<byte[]?, byte[]?> Record(int partition, long offset) => new()
        {
            TopicPartitionOffset = new TopicPartitionOffset("topic", partition, offset),
            Message = new Message<byte[]?, byte[]?>
            {
                Value = _serviceProvider == null ? [1] : Encoding.UTF8.GetBytes("\"message\""),
                Headers = [new Header("test-epoch", Encoding.UTF8.GetBytes(_epochs[partition].ToString(CultureInfo.InvariantCulture)))]
            }
        };

        public long StoredOffset(int partition) => _stored.GetValueOrDefault(partition);

        public long CommittedOffset(int partition) => _committed.GetValueOrDefault(partition);

        public async Task WaitForCommitAsync(int partition, long offset)
        {
            using CancellationTokenSource timeout = new(Timeout);

            while (CommittedOffset(partition) < offset)
            {
                await Task.Delay(1, timeout.Token);
            }
        }

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            if (_serviceProvider != null)
            {
                await HandleBatchRecordAsync(context, next, cancellationToken);

                return;
            }

            using (context)
            {
                KafkaOffset offset = (KafkaOffset)context.Envelope.BrokerMessageIdentifier;
                Delivery delivery = new(offset.TopicPartition.Partition.Value, offset.Offset, context.Envelope.Headers.GetValueOrDefault<int>("test-epoch"));
                Starts.Enqueue(delivery);

                if (_blocked.TryRemove((delivery.Partition, delivery.Offset), out ProcessingGate? gate))
                {
                    context.Incarnation.ReadCancellationToken.Register(() => gate.ReaderStopped.TrySetResult(true));
                    gate.Context = context;
                    gate.Started.TrySetResult(true);
                    await gate.Release.Task.WaitAsync(Timeout, gate.IgnoreCancellation ? CancellationToken.None : cancellationToken);

                    if (gate.SkipCommit)
                        return;
                }

                Completed.Enqueue(delivery);
                _completed[(delivery.Partition, delivery.Offset)] = 0;
                await Consumer.CommitAsync(offset);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (ProcessingGate gate in _gates)
            {
                gate.Release.TrySetResult(true);
            }

            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await Task.Run(Consumer.Dispose).WaitAsync(Timeout);
            _polls.Dispose();

            if (_serviceProvider != null)
                await _serviceProvider.DisposeAsync();
        }

        public bool IsEnabled(LogEvent logEvent) => true;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string text = formatter(state, exception);
            Logs.Enqueue(text);

            if (text.StartsWith("Consuming message ", StringComparison.Ordinal))
                AfterConsume?.Invoke();

            if (text.StartsWith("Stopping processing loop of channel", StringComparison.Ordinal))
                BeforeRestart?.Invoke();

            if (text.StartsWith("Skipping rollback restart", StringComparison.Ordinal))
                RollbackRestartObserved.TrySetResult(true);

            if (logLevel >= LogLevel.Error)
                Errors.Enqueue(formatter(state, exception));

            OnLog?.Invoke(text);
        }

        // Stops the consumer, like the disconnecting client does
        private async ValueTask RaiseClientDisconnectingAsync(TaskCompletionSource<bool> completed)
        {
            await Client.Disconnecting.InvokeAsync(
                Substitute.For<BrokerClient>("client", TimeProvider.System, Substitute.For<ISilverbackLogger>()));
            completed.TrySetResult(true);
        }

        private int CountConsumeLoops() => Logs.Count(log => log.StartsWith("Starting consume loop", StringComparison.Ordinal));

        private async ValueTask HandleBatchRecordAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            KafkaOffset offset = (KafkaOffset)context.Envelope.BrokerMessageIdentifier;
            Delivery delivery = new(offset.TopicPartition.Partition.Value, offset.Offset, context.Envelope.Headers.GetValueOrDefault<int>("test-epoch"));

            if (_blocked.TryRemove((delivery.Partition, delivery.Offset), out ProcessingGate? gate))
            {
                gate.Context = context;
                gate.Started.TrySetResult(true);
                await gate.Release.Task.WaitAsync(Timeout, gate.IgnoreCancellation ? CancellationToken.None : cancellationToken);

                if (gate.SkipCommit)
                    return;
            }

            await next(context, cancellationToken);
        }

        private async Task HandleBatchAsync(IAsyncEnumerable<IInboundEnvelope<string>> batch)
        {
            int count = 0;

            await foreach (IInboundEnvelope<string> envelope in batch)
            {
                KafkaOffset offset = (KafkaOffset)envelope.BrokerMessageIdentifier;
                Delivery delivery = new(offset.TopicPartition.Partition.Value, offset.Offset, envelope.Headers.GetValueOrDefault<int>("test-epoch"));
                Starts.Enqueue(delivery);
                Completed.Enqueue(delivery);
                _completed[(delivery.Partition, delivery.Offset)] = 0;
                count++;
            }

            if (AfterBatchEnumerated != null)
                await AfterBatchEnumerated.Invoke();

            CompletedBatchSizes.Enqueue(count);
        }
    }
}
