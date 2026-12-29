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
using Silverback.Messaging.Sequences;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    // The reader checks whether it read the last record before the end outside the assignment lock: the partition can be revoked
    // before it pauses it
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseAtEndCore_ShouldPausePartitionUnlessRevoked(bool isRevoked)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        await harness.StartAsync(0);

        if (isRevoked)
            harness.Revoke(0);

        // Called without the assignment lock: the idle consume loop only polls nothing, without touching the catch-up or revoked state
        harness.Consumer.PauseAtEndCore(LifecycleHarness.ToTopicPartition(0));

        harness.Pauses.ShouldBe(isRevoked ? [] : [LifecycleHarness.ToTopicPartition(0)]);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task EndOfPartition_ShouldPausePartitionOnceAndDisconnect_WhenCaughtUpInDisconnectMode()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TaskCompletionSource<bool> disconnected = NewSignal();
        harness.Client.DisconnectAsync().Returns(_ =>
        {
            disconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (_, _) =>
        {
            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };

        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Task.WaitAsync(Timeout);

        try
        {
            await harness.DeliverEndOfPartitionAsync(0, 1);

            harness.Pauses.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
            harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult(true);
        }

        // The record read last isn't committed by the subscriber: it's never committed, like a record filtered out
        await disconnected.Task.WaitAsync(Timeout);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);

        harness.Pauses.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        await harness.CaughtUpCallback.Received(1).OnConsumerCaughtUpAsync(harness.Consumer);
        harness.HasLog("Consumer caught up").ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task EndOfPartition_ShouldNotifyWithoutPausingOrDisconnecting_WhenCaughtUpInKeepConsumingMode()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });

        // Completed synchronously by the test, which therefore runs the rest of the notification before going on
        TaskCompletionSource callbackCompletion = new();
        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(harness.Consumer).Returns(callbackCompletion.Task);

        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        await harness.DeliverEndOfPartitionAsync(0, 1);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.CaughtUpCallback.ReceivedCalls().Any());
        callbackCompletion.SetResult();

        harness.Pauses.ShouldBeEmpty();
        _ = harness.Client.DidNotReceive().DisconnectAsync();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task CaughtUp_ShouldDisconnect_WhenCallbackFails()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TaskCompletionSource<bool> disconnected = NewSignal();
        harness.Client.DisconnectAsync().Returns(_ =>
        {
            disconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(harness.Consumer).Returns(Task.FromException(new InvalidOperationException("Callback failed")));

        await harness.StartAsync(0);
        await harness.DeliverEndOfPartitionAsync(0, 0);

        await disconnected.Task.WaitAsync(Timeout);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);

        await harness.CaughtUpCallback.Received(1).OnConsumerCaughtUpAsync(harness.Consumer);
        _ = harness.Client.Received(1).DisconnectAsync();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task CaughtUp_ShouldLogError_WhenDisconnectFails()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        harness.Client.DisconnectAsync().Returns(_ => ValueTask.FromException(new InvalidOperationException("Disconnect failed")));

        await harness.StartAsync(0);
        await harness.DeliverEndOfPartitionAsync(0, 0);

        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog("Failed to disconnect the caught-up consumer"));

        harness.Errors.ShouldHaveSingleItem().ShouldStartWith("Failed to disconnect the caught-up consumer");
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task CaughtUp_ShouldNotDisconnect_WhenReconnectedWhileInvokingCallback()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });

        // Completed synchronously by the test, which therefore runs the rest of the notification before going on
        TaskCompletionSource callbackCompletion = new();
        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(harness.Consumer).Returns(callbackCompletion.Task);

        await harness.StartAsync(0);
        await harness.DeliverEndOfPartitionAsync(0, 0);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.CaughtUpCallback.ReceivedCalls().Any());

        // A new native consumer starts a new catch-up
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.RaiseClientInitializedAsync();
        callbackCompletion.SetResult();

        _ = harness.Client.DidNotReceive().DisconnectAsync();
        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(ClientStatus.Initialized, true)]
    [InlineData(ClientStatus.Disconnecting, false)]
    public async Task EndOfPartition_ShouldPausePartitionOnlyIfClientIsInitialized_WhenCatchingUpToDisconnect(ClientStatus status, bool expectedPaused)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        await harness.StartAsync(0, 1);

        harness.Status = status;
        await harness.DeliverEndOfPartitionAsync(0, 0);

        harness.Pauses.ShouldBe(expectedPaused ? [LifecycleHarness.ToTopicPartition(0)] : []);
    }

    [Fact]
    public async Task ReadingLastRecord_ShouldMoveEndAfterLastRecordInFlight_WhenNoSequenceIsPending()
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader();
        await harness.StartAsync(0);
        await PollLifecycleRecordsAndEndAsync(harness, 8);

        // The records after the ones held by the sequence (5 to 7) are never committed, e.g. filtered out
        PartitionChannel channel = harness.GetChannel(0);
        await channel.SequenceStore.AddAsync(
            CreateLifecycleSequence(
                isPending: false,
                rollbackOffsets: [],
                commitOffsets:
                [
                    new KafkaOffset("topic", 0, 2),
                    new KafkaOffset("topic", 0, 4),
                    new KafkaOffset("topic", 1, 9),
                    new KafkaOffset(LifecycleHarness.ToTopicPartition(0), Offset.Unset)
                ]));

        await harness.Consumer.OnRecordReadAsync(channel, LifecycleHarness.ToTopicPartition(0), 7);
        await harness.Consumer.CommitAsync([.. Enumerable.Range(0, 4).Select(offset => new KafkaOffset("topic", 0, offset))]);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 0, 4));

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-2, false)] // Beginning
    [InlineData(-1, true)] // End: there is nothing left to be read
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task ReadingLastRecord_ShouldNotMoveEndBeforeIncompleteSequence_WhenPartitionIsSoughtInTheMeantime(
        long soughtOffset,
        bool expectedCaughtUp)
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader();
        await harness.StartAsync(0);
        await PollLifecycleRecordsAndEndAsync(harness, 6);

        PartitionChannel channel = harness.GetChannel(0);

        // The previous reader might still be checking the last record
        await Task.Run(() => harness.Consumer.Seek(ToOffset(0, soughtOffset))).WaitAsync(Timeout);
        await harness.WaitUntilRestartedAsync();

        await channel.SequenceStore.AddAsync(
            CreateLifecycleSequence(
                isPending: true,
                rollbackOffsets: [new KafkaOffset("topic", 0, 3), new KafkaOffset("topic", 0, 5)],
                commitOffsets: []));

        await harness.Consumer.OnRecordReadAsync(channel, LifecycleHarness.ToTopicPartition(0), 5);
        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 0, 2));

        harness.IsPartitionCaughtUp(0).ShouldBe(expectedCaughtUp);
    }

    [Fact]
    public async Task ReadingLastRecord_ShouldMoveEndBeforeIncompleteSequence_WhenEarlierRecordsAreCommittedOrInFlight()
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader();
        await harness.StartAsync(0);
        await PollLifecycleRecordsAsync(harness, 7);
        await harness.Consumer.CommitAsync([new KafkaOffset("topic", 0, 0), new KafkaOffset("topic", 0, 1)]);
        await harness.DeliverEndOfPartitionAsync(0, 7);

        // The pending sequence holds the records from 4 on
        PartitionChannel channel = harness.GetChannel(0);
        await channel.SequenceStore.AddAsync(
            CreateLifecycleSequence(
                isPending: true,
                rollbackOffsets: [new KafkaOffset("topic", 0, 4), new KafkaOffset("topic", 0, 6)],
                commitOffsets: []));
        await channel.SequenceStore.AddAsync(
            CreateLifecycleSequence(
                isPending: false,
                rollbackOffsets: [],
                commitOffsets: [new KafkaOffset("topic", 0, 2), new KafkaOffset("topic", 0, 5)]));

        await harness.Consumer.OnRecordReadAsync(channel, LifecycleHarness.ToTopicPartition(0), 6);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 0, 2));

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
    }

    [Fact]
    public async Task ReadingLastRecord_ShouldBeIgnored_WhenReadByReplacedChannel()
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader();
        await harness.StartAsync(0);
        await PollLifecycleRecordsAndEndAsync(harness, 3);

        using PartitionChannel replacedChannel = new(8, LifecycleHarness.ToTopicPartition(0), harness);
        await harness.Consumer.OnRecordReadAsync(replacedChannel, LifecycleHarness.ToTopicPartition(0), 2);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        // The records polled and not committed by the current channel are never committed (no sequence holds them)
        await harness.Consumer.OnRecordReadAsync(harness.GetChannel(0), LifecycleHarness.ToTopicPartition(0), 2);

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
    }

    [Fact]
    public async Task ReadingLastRecord_ShouldBeIgnored_WhenChannelIsEnding()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (_, _) =>
        {
            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0);
        await PollLifecycleRecordsAndEndAsync(harness, 3);
        await processing.Task.WaitAsync(Timeout);

        try
        {
            PartitionChannel channel = harness.GetChannel(0);
            harness.Consumer.EndChannel(channel);
            await harness.Consumer.OnRecordReadAsync(channel, LifecycleHarness.ToTopicPartition(0), 2);

            // Its records are consumed again once its processing is completed
            harness.GetChannel(0).ShouldBeSameAs(channel);
            harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    [Fact]
    public async Task Restart_ShouldResumePartitionPausedAtEnd_WhenItIsNotCaughtUp()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> neverReleased = NewSignal();
        harness.OnMessage = async (_, cancellationToken) =>
        {
            processing.TrySetResult(true);
            await neverReleased.Task.WaitAsync(Timeout, cancellationToken);
        };

        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await processing.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);

        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        // The stop cancels the processing of the record, which isn't committed
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        harness.Seeks.ShouldContain(new TopicPartitionOffset("topic", 0, 0));
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Paused.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldKeepPartitionPausedAtEnd_WhenReplayingCaughtUpPartition()
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();
        KafkaOffset offset = harness.HandlerCommits.ShouldHaveSingleItem();

        await harness.Consumer.RollbackAsync(offset);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Seeks.IsEmpty);

        // Waits for the restart, which seeks while holding the lock
        LifecycleHarness.WaitForAssignmentLock(harness.Consumer);

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);
        harness.Resumes.ShouldBeEmpty();
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
    }

    [Fact]
    public async Task Rollback_ShouldKeepPartitionPausedAtEnd_WhenOtherPartitionOfSharedChannelIsRolledBack()
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync(isSharedChannel: true);
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (_, _) =>
        {
            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };

        await harness.DeliverAsync((1, 0));
        await processing.Task.WaitAsync(Timeout);
        await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 1, 0));

        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0), LifecycleHarness.ToTopicPartition(1)], ignoreOrder: true);

        release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 1, 0)]);
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(1)]);
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
    }

    [Fact]
    public async Task Restart_ShouldKeepPartitionPausedAtEnd_WhenCaughtUpPartitionWasPausedByDefeatedRollback()
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();
        KafkaOffset offset = harness.HandlerCommits.ShouldHaveSingleItem();

        // The rollback restart is held, while the stop defeats it
        TaskCompletionSource<bool> releaseRestart = NewSignal();
        harness.OnLog = log =>
        {
            if (log.StartsWith("Stopping processing loop of channel topic[0]", StringComparison.Ordinal))
                releaseRestart.Task.Wait(Timeout).ShouldBeTrue();
        };

        try
        {
            await harness.Consumer.RollbackAsync(offset);
            await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releaseRestart.TrySetResult(true);
        }

        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog("Skipping rollback restart"));

        await harness.StartAgainAsync();

        harness.Resumes.ShouldBeEmpty();
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
    }

    // Partition 0 is caught up and paused at its end, while partition 1 is still catching up
    private static async Task<LifecycleHarness> StartLifecycleHarnessWithCaughtUpPartitionAsync(bool isSharedChannel = false)
    {
        LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.Disconnect,
            ProcessPartitionsIndependently = !isSharedChannel
        });

        try
        {
            await harness.StartAsync(0, 1);
            await harness.DeliverAsync((0, 0));
            await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
            await harness.DeliverEndOfPartitionAsync(0, 1);

            harness.IsPartitionCaughtUp(0).ShouldBeTrue();
            harness.IsPartitionCaughtUp(1).ShouldBeFalse();
            harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

            return harness;
        }
        catch (Exception)
        {
            await harness.DisposeAsync();
            throw;
        }
    }

    // The reader is held by the first record, for the test to notify the last one in its place
    private static LifecycleHarness CreateLifecycleHarnessWithHeldReader() =>
        new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming })
        {
            OnMessage = (_, cancellationToken) => NewSignal().Task.WaitAsync(Timeout, cancellationToken)
        };

    private static Task PollLifecycleRecordsAsync(LifecycleHarness harness, int count) =>
        harness.DeliverAsync([.. Enumerable.Range(0, count).Select(offset => (0, (long)offset))]);

    private static async Task PollLifecycleRecordsAndEndAsync(LifecycleHarness harness, int count)
    {
        await PollLifecycleRecordsAsync(harness, count);
        await harness.DeliverEndOfPartitionAsync(0, count);
    }

    private static ISequence CreateLifecycleSequence(
        bool isPending,
        IReadOnlyCollection<IBrokerMessageIdentifier> rollbackOffsets,
        IReadOnlyCollection<IBrokerMessageIdentifier> commitOffsets)
    {
        // Created first, since it sets up other substitutes
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ISequence sequence = Substitute.For<ISequence>();
        sequence.Context.Returns(context);
        sequence.SequenceId.Returns(Guid.NewGuid().ToString());
        sequence.IsPending.Returns(isPending);
        sequence.GetRollbackIdentifiers().Returns(rollbackOffsets);
        sequence.GetCommitIdentifiers().Returns(commitOffsets);

        return sequence;
    }
}
