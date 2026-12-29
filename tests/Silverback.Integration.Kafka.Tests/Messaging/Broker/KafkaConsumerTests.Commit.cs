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
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    private const string RollbackRestartSkippedLog = "Skipping rollback restart";

    [Fact]
    public async Task CommitAsync_ShouldCommitEveryCommitOffsetEachOffsets()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = 3 });
        await harness.StartAsync(0);

        await harness.DeliverAsync([.. Enumerable.Range(0, 7).Select(offset => (0, (long)offset))]);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 7);

        harness.Stored.Select(offset => offset.Offset.Value).ShouldBe([1L, 2L, 3L, 4L, 5L, 6L, 7L]);
        harness.Client.Received(2).Commit();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_ShouldStoreOffsetOnlyOnceAllPrecedingMessagesAreResolved(bool processPartitionsIndependently)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = processPartitionsIndependently
        });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0), (1, 1), (1, 5));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];

        await harness.Consumer.CommitAsync(handled[1]);
        await harness.Consumer.CommitAsync(handled[2]);

        harness.Stored.ShouldBeEmpty();
        harness.Client.DidNotReceive().Commit();

        await harness.Consumer.CommitAsync(handled[0]);

        harness.Stored.ShouldBe([ToOffset(1, 6)]);
        harness.Client.Received(1).Commit();
    }

    [Fact]
    public async Task CommitAsync_ShouldCountMessageHeldBackByPreviousOne_WhenCommittingEachTwoMessages()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = 2 });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];

        // Nothing to commit yet, even if two messages are processed
        await harness.Consumer.CommitAsync(handled[1]);
        await harness.Consumer.CommitAsync(handled[2]);

        harness.Client.DidNotReceive().Commit();

        await harness.Consumer.CommitAsync(handled[0]);

        harness.Stored.ShouldBe([ToOffset(0, 3)]);
        harness.Client.Received(1).Commit();
    }

    [Fact]
    public async Task CommitAsync_ShouldNotCommitBecauseOfMessageHeldBackByPreviousOne_WhenCommittingEachTwoMessages()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = 2 });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];

        await harness.Consumer.CommitAsync(handled[0]);
        await harness.Consumer.CommitAsync(handled[2]);

        // Otherwise the last two messages would wait for another one
        harness.Stored.ShouldBe([ToOffset(0, 1)]);
        harness.Client.DidNotReceive().Commit();

        await harness.Consumer.CommitAsync(handled[1]);

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 3)]);
        harness.Client.Received(1).Commit();
    }

    [Fact]
    public async Task CommitAsync_ShouldNotCountHeldBackMessageForCommitOfOtherPartition_WhenCommittingEachTwoMessages()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = 2 });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0), (1, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);

        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 1, 1));
        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 0, 0));

        harness.Client.DidNotReceive().Commit();

        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 1, 0));

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(1, 2)]);
        harness.Client.Received(1).Commit();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_ShouldCountSequenceOnce_WhenItSpansSeveralPartitions(bool isHeldBackOffsetLast)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = 2 });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0), (1, 1), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 4);

        // Its message of the second partition is held back by the previous one
        KafkaOffset[] offsets = [new("topic", 0, 0), new("topic", 1, 1)];
        await harness.Consumer.CommitAsync(isHeldBackOffsetLast ? offsets : [.. offsets.Reverse()]);
        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 0, 1));

        harness.Client.DidNotReceive().Commit();

        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 1, 0));

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 2), ToOffset(1, 2)]);
        harness.Client.Received(1).Commit();
    }

    [Fact]
    public async Task CommitAsync_ShouldCommitAfterTwoMessages_WhenTheirOffsetsAreStoredTogether()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = 2 });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);

        // Both messages are resolved before either is committed
        harness.GetContext(0, 0).ReportOutcome(DeliveryOutcome.Committed);
        harness.GetContext(0, 1).ReportOutcome(DeliveryOutcome.Committed);

        await harness.Consumer.CommitAsync(harness.Handled.First());

        harness.Stored.ShouldBe([ToOffset(0, 2)]);
        harness.Client.DidNotReceive().Commit();

        await harness.Consumer.CommitAsync(harness.Handled.Last());

        harness.Stored.Count.ShouldBe(1);
        harness.Client.Received(1).Commit();
    }

    // Only the callback invoked by the client can fail, once the offsets are committed
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    public async Task CommitAsync_ShouldNotCommitAgain_WhenRepeatedAfterClientFailed(int commitOffsetEach, int messagesCount)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = commitOffsetEach });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync([.. Enumerable.Range(0, messagesCount).Select(offset => (0, (long)offset))]);
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == messagesCount);
        KafkaOffset lastHandled = harness.Handled.Last();
        harness.Client.When(client => client.Commit()).Do(_ => throw new KafkaException(ErrorCode.Local_State));

        foreach (KafkaOffset handled in harness.Handled.SkipLast(1))
        {
            await harness.Consumer.CommitAsync(handled);
        }

        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(lastHandled).AsTask());

        // By the error policy that skips the message
        await harness.Consumer.CommitAsync(lastHandled);

        harness.Client.Received(1).Commit();
        harness.Stored.Count.ShouldBe(messagesCount);
    }

    // Or a fast reader could resolve the record before it's tracked
    [Fact]
    public async Task DispatchPolledResult_ShouldTrackRecordBeforeWritingItToChannel()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        PartitionChannel channel = harness.GetChannel(0);
        List<Offset?> expectedOffsets = [];
        harness.OnLog = text =>
        {
            if (text.StartsWith("Writing message", StringComparison.Ordinal))
                expectedOffsets.Add(channel.GetTracker(LifecycleHarness.ToTopicPartition(0))?.ExpectedOffset);
        };

        await harness.DeliverAsync((0, 3));

        expectedOffsets.ShouldBe([new Offset(4)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_ShouldStoreOnlyResolvedPrefix_WhenChannelIsEnding(bool isSought)
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (offset, _) =>
            offset.Offset == 2 ? release.Task.WaitAsync(Timeout, CancellationToken.None) : Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        PartitionChannel channel = harness.GetChannel(0);
        Task stopTask = Task.CompletedTask;

        if (isSought)
            harness.Seek(new TopicPartitionOffset("topic", 0, 0));
        else
            stopTask = harness.Consumer.StopAsync().AsTask();

        await LifecycleHarness.WaitUntilAsync(() => channel.IsReadingStopping && channel.IsEnding);
        await harness.Consumer.CommitAsync(harness.Handled.ElementAt(1));

        harness.Stored.ShouldBeEmpty();

        await harness.Consumer.CommitAsync(harness.Handled.ElementAt(0));

        harness.Stored.ShouldBe([ToOffset(0, 2)]);

        release.TrySetResult(true);
        await stopTask.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_ShouldCommitOnlyRecordsPrecedingRolledBackOne_WhenRestartIsPending(bool useClientSideOffsetStore)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, useClientSideOffsetStore));
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];

        TaskCompletionSource<bool> releaseRestart = NewSignal();
        HoldRestart(harness, releaseRestart);
        await harness.Consumer.RollbackAsync(handled[1]);

        foreach (KafkaOffset offset in handled)
        {
            await harness.Consumer.CommitAsync(offset);
        }

        harness.Stored.ShouldBe([ToOffset(0, 1)]);

        releaseRestart.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 1)]);

        // The records of the replaced channel don't count anymore, not even the ones preceding the rolled back one
        await harness.Consumer.CommitAsync(handled);

        harness.Stored.Count.ShouldBe(1);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("started", "stopping", false)]
    [InlineData("started", "stopping", true)]
    [InlineData("started", "stopped", false)]
    [InlineData("started", "stopped", true)]
    [InlineData("started", "restarted", false)]
    [InlineData("started", "restarted", true)]
    [InlineData("stopping", "stopping", false)]
    [InlineData("stopping", "stopping", true)]
    [InlineData("stopping", "stopped", false)]
    [InlineData("stopping", "stopped", true)]
    [InlineData("stopped", "stopped", false)]
    [InlineData("stopped", "stopped", true)]
    [InlineData("stopped", "restarted", false)]
    [InlineData("stopped", "restarted", true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The stop is awaited before the harness is disposed")]
    public async Task CommitAsync_ShouldCommitOnlyRecordsPrecedingRolledBackOne_WhenConsumerIsStopped(
        string rollbackPhase,
        string commitPhase,
        bool useClientSideOffsetStore)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, useClientSideOffsetStore));
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (offset, _) =>
        {
            if (offset.Offset != 2)
                return;

            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await processing.Task.WaitAsync(Timeout);
        KafkaOffset[] handled = [.. harness.Handled];

        Gate? stop = null;

        // The processing of the last record holds the channel
        try
        {
            await EnterPhaseAsync("started");

            stop = HoldStop(harness);
            Task stopping = Task.Run(() => harness.Consumer.StopAsync(false).AsTask());
            await stop.Started.Task.WaitAsync(Timeout);
            await EnterPhaseAsync("stopping");

            stop.Release.TrySetResult(true);
            await stopping.WaitAsync(Timeout);
            await EnterPhaseAsync("stopped");

            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

            // Only the new loop can poll once the previous one stopped, and it reads the assignment before its first poll
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
            await harness.PollAsync(() => null);
            await EnterPhaseAsync("restarted");

            harness.Stored.ShouldBe([ToOffset(0, 1)]);
        }
        finally
        {
            stop?.Release.TrySetResult(true);
            release.TrySetResult(true);
        }

        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 1)]);
        harness.Errors.ShouldBeEmpty();

        async Task EnterPhaseAsync(string phase)
        {
            if (phase == rollbackPhase)
                await harness.Consumer.RollbackAsync(handled[1]);

            if (phase != commitPhase)
                return;

            foreach (KafkaOffset offset in handled)
            {
                await harness.Consumer.CommitAsync(offset);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_ShouldCommitRecordsOfOtherPartitions_WhenRestartOfSharedChannelIsPending(bool useClientSideOffsetStore)
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, useClientSideOffsetStore) with { ProcessPartitionsIndependently = false });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0), (1, 1), (0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];

        TaskCompletionSource<bool> releaseRestart = NewSignal();
        HoldRestart(harness, releaseRestart);
        await harness.Consumer.RollbackAsync(handled[2]);
        await harness.Consumer.CommitAsync(handled[0]);

        harness.Stored.ShouldBe([ToOffset(1, 1)]);

        releaseRestart.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // The committed record isn't consumed again
        harness.Seeks.ShouldBe([ToOffset(0, 0), ToOffset(1, 1)], true);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The rebalance is awaited before the harness is disposed")]
    public async Task CommitAsync_ShouldCommitAlsoPartitionBeingRevoked_WhenChannelIsEndingWithoutRollback(bool useClientSideOffsetStore)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, useClientSideOffsetStore) with
        {
            ProcessPartitionsIndependently = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (offset, _) =>
        {
            if (offset.TopicPartition.Partition.Value != 1)
                return;

            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0));
        await processing.Task.WaitAsync(Timeout);
        KafkaOffset[] handled = [.. harness.Handled];
        PartitionChannel channel = harness.GetChannel(0);

        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });
        await LifecycleHarness.WaitUntilAsync(() => IsRevocationWaiting(channel));

        await harness.Consumer.CommitAsync(handled[0]);

        // Committed by the callback, before the partition is revoked
        harness.Stored.ShouldBe([ToOffset(0, 1)]);
        harness.Client.DidNotReceive().Commit();

        await harness.Consumer.CommitAsync(handled[1]);

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(1, 1)]);

        harness.Client.ClearReceivedCalls();
        release.TrySetResult(true);
        await rebalance;

        harness.Client.Received(1).Commit();

        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(new long[] { 0, 1 }, new long[] { 0, 1 }, 1L, 2L)]
    [InlineData(new long[] { 0, 1 }, new long[] { 0, 1 }, -1L, 0L)]
    [InlineData(new long[] { 0 }, new long[] { 1 }, 1L, 1L)]
    public async Task Rollback_ShouldSkipOnlyRecordsStoredBeforeFailedCommit_WhenClientSideOffsetStoreIsUsed(
        long[] failedCommitOffsets,
        long[] rolledBackOffsets,
        long storedOffset,
        long expectedSeekOffset)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings() });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];

        // The offsets are stored to the client side offset store (by the subscriber, together with its changes) before committing
        if (storedOffset >= 0)
            harness.SetStoredOffsets(new KafkaOffset("topic", 0, storedOffset));

        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);

        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync([.. failedCommitOffsets.Select(offset => handled[offset])]).AsTask());

        harness.BeforeStore = null;

        await harness.Consumer.RollbackAsync([.. rolledBackOffsets.Select(offset => handled[offset])]);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);

        // The records whose failed commit was stored are processed already, unlike the ones stored by a later failed processing
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, expectedSeekOffset)]);
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Paused.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldSkipStoredRecord_WhenItsCommitFailedAndRecordOfOtherPartitionIsRolledBack()
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, true) with { ProcessPartitionsIndependently = false });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);
        KafkaOffset[] handled = [.. harness.Handled];

        harness.SetStoredOffsets(handled[0]);
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(handled[0]).AsTask());
        harness.BeforeStore = null;

        // Rolled back by its error policies
        await harness.Consumer.RollbackAsync(handled);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 1), ToOffset(1, 0)], true);
    }

    [Fact]
    public async Task Rollback_ShouldLoadStoredOffsetsOnlyOnce_WhenFailedCommitOfOtherPartitionSucceedsWhenRepeated()
    {
        await using LifecycleHarness harness = new(configuration =>
            WithOffsetStore(configuration, true) with { ProcessPartitionsIndependently = false });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);
        KafkaOffset[] handled = [.. harness.Handled];

        // An error policy can commit the record again
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(handled[0]).AsTask());
        harness.BeforeStore = null;
        await harness.Consumer.CommitAsync(handled[0]);

        int loadsCount = 0;
        harness.BeforeGetStore = () => Interlocked.Increment(ref loadsCount);

        await harness.Consumer.RollbackAsync(handled[1]);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);

        await harness.Consumer.RollbackAsync(harness.Handled.Last());
        await harness.WaitUntilRestartedAsync();

        loadsCount.ShouldBe(1);
        harness.Seeks.ShouldBe([ToOffset(1, 0), ToOffset(1, 0)]);
    }

    [Fact]
    public async Task Rollback_ShouldNotLoadStoredOffsets_WhenFailedCommitSucceededWhenRepeatedBeforeStop()
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        KafkaOffset handled = harness.Handled.Single();

        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(handled).AsTask());
        harness.BeforeStore = null;
        await harness.Consumer.CommitAsync(handled);

        int loadsCount = 0;
        harness.BeforeGetStore = () => Interlocked.Increment(ref loadsCount);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);

        await harness.Consumer.RollbackAsync(harness.Handled.Last());
        await harness.WaitUntilRestartedAsync();

        loadsCount.ShouldBe(0);
        harness.Seeks.ShouldBe([ToOffset(0, 1)]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The restart is awaited before the harness is disposed")]
    public async Task Rollback_ShouldBeHonored_WhenRequestedWhileRestartLoadsStoredOffsets()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings() });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];

        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(handled).AsTask());
        harness.BeforeStore = null;

        // Requested once the processing of the rolled back channel is completed, while the restart loads the stored offsets
        Task lateRollback = Task.CompletedTask;
        harness.BeforeGetStore = () =>
        {
            harness.BeforeGetStore = null;
            lateRollback = harness.Consumer.RollbackAsync(handled[0]).AsTask();
        };

        await harness.Consumer.RollbackAsync(handled[2]);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);
        await lateRollback.WaitAsync(Timeout);

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("stop")]
    [InlineData("revocation")]
    [InlineData("reassignment")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The restart is awaited before the harness is disposed")]
    public async Task Rollback_ShouldTriggerReconnectOnlyIfStillCurrent_WhenLoadingStoredOffsetsFails(string? overtakingEvent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings() });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        KafkaOffset offset = harness.Handled.ShouldHaveSingleItem();

        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(offset).AsTask());
        harness.BeforeStore = null;

        TaskCompletionSource<bool> reconnected = NewSignal();
        harness.Client.ReconnectAsync().Returns(_ =>
        {
            reconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        TaskCompletionSource<bool> loadFailed = NewSignal();
        harness.BeforeGetStore = () =>
        {
            harness.BeforeGetStore = null;

            if (overtakingEvent == "stop")
                harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            else if (overtakingEvent != null)
                harness.Revoke(0);

            if (overtakingEvent == "reassignment")
                harness.AssignOffsets([ToOffset(0, 0)]);

            loadFailed.TrySetResult(true);

            throw new InvalidOperationException("The offset store is unavailable.");
        };

        harness.HasLog(RollbackRestartSkippedLog).ShouldBeFalse();

        await harness.Consumer.RollbackAsync(offset);
        await loadFailed.Task.WaitAsync(Timeout);

        if (overtakingEvent != null)
        {
            // Logged by the restart's catch block after deciding not to reconnect, the last step of the skipped restart
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(RollbackRestartSkippedLog));

            harness.HasLog("Error occurred (re)starting").ShouldBeFalse();
            _ = harness.Client.DidNotReceive().ReconnectAsync();
        }
        else
        {
            await reconnected.Task.WaitAsync(Timeout);

            harness.HasLog("Error occurred (re)starting").ShouldBeTrue();
            harness.HasLog(RollbackRestartSkippedLog).ShouldBeFalse();
        }

        harness.Seeks.ShouldBeEmpty();
        harness.Resumes.Count.ShouldBe(overtakingEvent == "reassignment" ? 1 : 0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The restart is awaited before the harness is disposed")]
    public async Task Rollback_ShouldNotReconnect_WhenLoadingStoredOffsetsFailsAndConsumerIsRestarted()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings() });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        KafkaOffset offset = harness.Handled.ShouldHaveSingleItem();

        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(offset).AsTask());
        harness.BeforeStore = null;

        harness.BeforeGetStore = () =>
        {
            harness.BeforeGetStore = null;

            throw new InvalidOperationException("The offset store is unavailable.");
        };

        // The user restarts the consumer after the failure is found to be still relevant, but before the reconnection is requested
        harness.OnLog = text =>
        {
            if (!text.StartsWith("Error occurred (re)starting", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            harness.Consumer.StartAsync().AsTask().Wait(Timeout).ShouldBeTrue();
        };

        await harness.Consumer.RollbackAsync(offset);
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog("Ignoring the reconnect request"));

        await harness.Client.DidNotReceive().ReconnectAsync();
    }

    private static KafkaConsumerConfiguration WithOffsetStore(KafkaConsumerConfiguration configuration, bool useClientSideOffsetStore) =>
        configuration with { ClientSideOffsetStore = useClientSideOffsetStore ? new InMemoryKafkaOffsetStoreSettings() : null };

    // Holds the next restart before it waits for the processing of the ended channel
    private static void HoldRestart(LifecycleHarness harness, TaskCompletionSource<bool> release) =>
        harness.OnLog = log =>
        {
            if (!log.StartsWith(ChannelStoppingLog, StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            release.Task.Wait(Timeout).ShouldBeTrue();
        };
}
