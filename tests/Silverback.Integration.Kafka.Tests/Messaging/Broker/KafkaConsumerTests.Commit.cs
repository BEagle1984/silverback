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

        // One commit at a time, or they would be merged
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await harness.ShouldHaveCommittedAsync(1);
        await harness.DeliverAsync((0, 3), (0, 4), (0, 5));
        await harness.ShouldHaveCommittedAsync(2);
        await harness.DeliverAsync((0, 6));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 7);

        harness.Stored.Select(offset => offset.Offset.Value).ShouldBe([1L, 2L, 3L, 4L, 5L, 6L, 7L]);
        await harness.ShouldHaveCommittedAsync(2);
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
        await harness.ShouldHaveCommittedAsync(0);

        await harness.Consumer.CommitAsync(handled[0]);

        harness.Stored.ShouldBe([ToOffset(1, 6)]);
        await harness.ShouldHaveCommittedAsync(1);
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

        await harness.ShouldHaveCommittedAsync(0);

        await harness.Consumer.CommitAsync(handled[0]);

        harness.Stored.ShouldBe([ToOffset(0, 3)]);
        await harness.ShouldHaveCommittedAsync(1);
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
        await harness.ShouldHaveCommittedAsync(0);

        await harness.Consumer.CommitAsync(handled[1]);

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 3)]);
        await harness.ShouldHaveCommittedAsync(1);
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

        await harness.ShouldHaveCommittedAsync(0);

        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 1, 0));

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(1, 2)]);
        await harness.ShouldHaveCommittedAsync(1);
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

        await harness.ShouldHaveCommittedAsync(0);

        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 1, 0));

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 2), ToOffset(1, 2)]);
        await harness.ShouldHaveCommittedAsync(1);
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
        await harness.ShouldHaveCommittedAsync(0);

        await harness.Consumer.CommitAsync(harness.Handled.Last());

        harness.Stored.Count.ShouldBe(1);
        await harness.ShouldHaveCommittedAsync(1);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    public async Task CommitAsync_ShouldNotThrowButCommitOffsetsAgain_WhenCommitFails(int commitOffsetEach, int messagesCount)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CommitOffsetEach = commitOffsetEach });
        await harness.StartAsync(0);
        harness.OnCommit = () => new CommittedOffsets(null, new Error(ErrorCode.Local_TimedOut));

        await harness.DeliverAsync([.. Enumerable.Range(0, messagesCount).Select(offset => (0, (long)offset))]);
        await harness.ShouldHaveCommittedAsync(1);

        harness.OnCommit = null;
        await harness.DeliverAsync([.. Enumerable.Range(messagesCount, messagesCount).Select(offset => (0, (long)offset))]);
        await harness.ShouldHaveCommittedAsync(2);

        harness.Commits.Last().ShouldBe([ToOffset(0, 2 * messagesCount)]);
        harness.HandlerCommits.Count.ShouldBe(2 * messagesCount);
        harness.Seeks.ShouldBeEmpty();
    }

    [Fact]
    public async Task ResetAssignment_ShouldForgetUncommittedOffsets()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        harness.OnCommit = () => new CommittedOffsets(null, new Error(ErrorCode.Local_TimedOut));
        await harness.DeliverAsync((0, 0));
        await harness.ShouldHaveCommittedAsync(1);

        harness.OnCommit = null;
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        harness.Consumer.ResetAssignment([]);
        await harness.StartAsync(1);
        await harness.DeliverAsync((1, 0));
        await harness.ShouldHaveCommittedAsync(2);

        harness.Commits.Last().ShouldBe([ToOffset(1, 1)]);
    }

    [Fact]
    public async Task CommitAsync_ShouldStoreOffsetWithNextMessage_WhenStoringItFails()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        // The commit specifies the offsets, so the client wouldn't check again whether it can accept them
        harness.Consumer.CommitStoredOffsets();
        await harness.ShouldHaveCommittedAsync(0);

        harness.BeforeStore = null;
        await harness.DeliverAsync((0, 1));
        await harness.ShouldHaveCommittedAsync(1);

        harness.Stored.ShouldBe([ToOffset(0, 2)]);
        harness.Seeks.ShouldBeEmpty();
        harness.Errors.ShouldHaveSingleItem().ShouldContain("topic[0]@0");
    }

    [Fact]
    public async Task CommitAsync_ShouldCommitOnlyPartitionWhosePositionGoesBack()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.ShouldHaveCommittedAsync(1);
        await harness.DeliverAsync((1, 0));
        await harness.ShouldHaveCommittedAsync(2);
        await harness.DeliverAsync((0, 1));
        await harness.ShouldHaveCommittedAsync(3);
        harness.Commits.Last().ShouldBe([ToOffset(0, 2)]);

        harness.Seek(ToOffset(0, 0));
        await harness.WaitUntilRestartedAsync();

        // The seek alone doesn't commit
        await harness.ShouldHaveCommittedAsync(3);

        await harness.DeliverAsync((0, 0));
        await harness.ShouldHaveCommittedAsync(4);

        harness.Commits.Last().ShouldBe([ToOffset(0, 1)]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the disposal")]
    public async Task OnPartitionsRevoked_ShouldReleaseAlsoPartitionsAddedByCallback_WhenProtocolIsEager()
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (offset, _) => offset.TopicPartition.Partition.Value == 1
            ? release.Task.WaitAsync(Timeout, CancellationToken.None)
            : Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        KafkaOffset handled = harness.Handled.Single();
        PartitionChannel channel = harness.GetChannel(1);

        // Lists only the partition assigned by the broker
        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });
        await LifecycleHarness.WaitUntilAsync(() => IsRevocationWaiting(channel));
        await harness.Consumer.CommitAsync(handled);
        release.TrySetResult(true);
        await rebalance;

        harness.Commits.Last(offsets => offsets != null).ShouldBe([ToOffset(1, 1)]);
        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
        int commitsCount = harness.Commits.Count;

        await harness.Consumer.CommitAsync(handled);

        await harness.ShouldHaveCommittedAsync(commitsCount);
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
        await harness.ShouldHaveCommittedAsync(0);

        await harness.Consumer.CommitAsync(handled[1]);

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(1, 1)]);

        release.TrySetResult(true);
        await rebalance;

        harness.Commits.ShouldNotBeEmpty();
        harness.Commits.Last(offsets => offsets != null).ShouldBe([ToOffset(0, 1), ToOffset(1, 1)], true);

        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldBeHonored_WhenRequestedWhileRestartIsPending()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];
        PartitionChannel channel = harness.GetChannel(0);

        // Requested once the processing of the rolled back channel is completed
        TaskCompletionSource<bool> releaseRestart = NewSignal();
        HoldRestart(harness, releaseRestart);
        await harness.Consumer.RollbackAsync(handled[2]);
        await channel.Incarnation!.Dead.WaitAsync(Timeout);
        await harness.Consumer.RollbackAsync(handled[0]);

        releaseRestart.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 0)]);
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("stop")]
    [InlineData("revocation")]
    [InlineData("reassignment")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The restart is awaited before the harness is disposed")]
    public async Task Rollback_ShouldTriggerReconnectOnlyIfStillCurrent_WhenRestartFails(string? overtakingEvent)
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        KafkaOffset offset = harness.Handled.ShouldHaveSingleItem();

        TaskCompletionSource<bool> reconnected = NewSignal();
        harness.Client.ReconnectAsync().Returns(_ =>
        {
            reconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        TaskCompletionSource<bool> restartFailed = NewSignal();
        harness.OnLog = log =>
        {
            if (!log.StartsWith(ChannelStoppingLog, StringComparison.Ordinal))
                return;

            harness.OnLog = null;

            if (overtakingEvent == "stop")
                harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            else if (overtakingEvent != null)
                harness.Revoke(0);

            if (overtakingEvent == "reassignment")
                harness.AssignOffsets([ToOffset(0, 0)]);

            restartFailed.TrySetResult(true);

            throw new InvalidOperationException("The logger failed.");
        };

        harness.HasLog(RollbackRestartSkippedLog).ShouldBeFalse();

        await harness.Consumer.RollbackAsync(offset);
        await restartFailed.Task.WaitAsync(Timeout);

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
    public async Task Rollback_ShouldNotReconnect_WhenRestartFailsAndConsumerIsRestarted()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        KafkaOffset offset = harness.Handled.ShouldHaveSingleItem();

        bool isFailing = true;
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ =>
        {
            if (isFailing)
                throw new KafkaException(ErrorCode.Local_State);
        });

        // The user restarts the consumer after the failure is found to be still relevant, but before the reconnection is requested
        harness.OnLog = text =>
        {
            if (!text.StartsWith("Error occurred (re)starting", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            isFailing = false;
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
