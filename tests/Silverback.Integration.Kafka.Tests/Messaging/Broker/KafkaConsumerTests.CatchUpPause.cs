// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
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
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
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
        harness.OnMessage = async (offset, _) =>
        {
            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
            await harness.Consumer.CommitAsync(offset);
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

    // The client reports the end only some time after returning the last message, which is enough for the consumer to be caught up when the
    // message is consumed again
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task CaughtUp_ShouldLeaveMessagePastEndUntilPartitionIsResumed_WhenCallbackIsRunning(bool isResumed)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        TaskCompletionSource<bool> isCallbackInvoked = NewSignal();
        TaskCompletionSource callbackCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(harness.Consumer).Returns(_ =>
        {
            isCallbackInvoked.TrySetResult(true);

            return callbackCompletion.Task;
        });

        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 0));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0));
        await isCallbackInvoked.Task.WaitAsync(Timeout);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 1));

        harness.Paused.ShouldBe([partition]);

        if (isResumed)
        {
            harness.Consumer.Resume([partition]);
            await harness.DeliverAsync((0, 1));
            await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Contains(new KafkaOffset(partition, 1)));
            harness.Paused.ShouldBeEmpty();
        }

        harness.Handled.Count(offset => offset.Offset == 1).ShouldBe(isResumed ? 1 : 0);
        callbackCompletion.SetResult();
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(CatchUpMode.Disconnect, true)]
    [InlineData(CatchUpMode.KeepConsuming, false)]
    public async Task EndOfPartition_ShouldPauseInputOfIncarnationUntilResumed(CatchUpMode mode, bool expectedPaused)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = mode });
        await harness.StartAsync(0, 1);
        ChannelIncarnation incarnation = harness.GetChannel(0).Incarnation.ShouldNotBeNull();
        KafkaOffset offset = new("topic", 0, 0);
        await harness.DeliverAsync((0, 0));
        harness.Consumer.Pause([LifecycleHarness.ToTopicPartition(1)]);
        incarnation.IsInputPaused(offset).ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(0, 1);

        incarnation.IsInputPaused(offset).ShouldBe(expectedPaused);
        incarnation.IsInputPaused(new KafkaOffset("topic", 1, 0)).ShouldBeFalse();

        harness.Consumer.Resume([LifecycleHarness.ToTopicPartition(0)]);

        incarnation.IsInputPaused(offset).ShouldBeFalse();
    }

    // The callback can be waiting for the messages to be processed again
    [Theory]
    [InlineData("rollback")]
    [InlineData("stop")]
    [InlineData("revocation")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler runs before the harness is disposed")]
    public async Task CaughtUp_ShouldResumeReplayedPartitionPausedAtEnd_WhenItIsRestartedWhileCallbackIsRunning(string interruption)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        TaskCompletionSource<bool> isCallbackInvoked = NewSignal();
        TaskCompletionSource callbackCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(harness.Consumer).Returns(_ =>
        {
            isCallbackInvoked.TrySetResult(true);

            return callbackCompletion.Task;
        });
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await isCallbackInvoked.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 0));
        harness.Consumer.Resume([partition]);
        await harness.WaitUntilRestartedAsync();

        Gate processing = new();
        harness.OnMessage = async (offset, _) =>
        {
            harness.OnMessage = null;
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);

            if (interruption == "rollback")
                await harness.Consumer.RollbackAsync(offset);
        };
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        harness.Paused.ShouldBe([partition]);

        switch (interruption)
        {
            case "rollback":
                int seeksCount = harness.Seeks.Count;
                processing.Release.TrySetResult(true);
                await LifecycleHarness.WaitUntilAsync(() => harness.Seeks.Count > seeksCount);
                await harness.WaitUntilRestartedAsync();
                break;
            case "stop":
                Task stopTask = harness.Consumer.StopAsync().AsTask();
                processing.Release.TrySetResult(true);
                await stopTask.WaitAsync(Timeout);
                await harness.StartAgainAsync();
                break;
            default:
                PartitionChannel channel = harness.GetChannel(0);
                Task revocationTask = harness.PollAsync(() =>
                {
                    harness.Revoke(0);

                    return null;
                });
                await LifecycleHarness.WaitUntilAsync(() => channel.IsEnding);
                processing.Release.TrySetResult(true);
                await revocationTask;

                // The reader can still be handling the last record
                await harness.Consumer.OnRecordReadAsync(channel, partition, 0);
                await harness.PollAsync(() =>
                {
                    harness.AssignOffsets([new TopicPartitionOffset(partition, 0)]);

                    return null;
                });
                break;
        }

        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));

        harness.Paused.ShouldBe([partition]);
        harness.CaughtUpCallback.ReceivedCalls().Count().ShouldBe(1);
        callbackCompletion.SetResult();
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

        // It must still be paused if the client goes on polling
        harness.Status = ClientStatus.Initialized;
        await harness.DeliverEndOfPartitionAsync(0, 0);

        harness.Pauses.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
    }

    [Fact]
    public async Task CommitAsync_ShouldCatchUp_WhenEveryRecordBeforeEndIsResolved()
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader();
        await harness.StartAsync(0);
        await PollLifecycleRecordsAndEndAsync(harness, 4);

        await harness.Consumer.CommitAsync([ToKafkaOffset(0), ToKafkaOffset(2), ToKafkaOffset(3)]);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.Consumer.CommitAsync(ToKafkaOffset(1));

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    [InlineData(20, true)]
    [InlineData(-2, false)] // Beginning
    [InlineData(-1, true)] // End: there is nothing left to be read
    [InlineData(-2000, false)] // Looked up like the last records
    [InlineData(-2002, false)]
    public async Task Seek_ShouldCatchUp_WhenPartitionIsSoughtToItsEnd(long soughtOffset, bool expectedCaughtUp)
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader();
        await harness.StartAsync(0);
        await PollLifecycleRecordsAndEndAsync(harness, 6);

        harness.Seek(ToOffset(0, soughtOffset));
        await harness.WaitUntilRestartedAsync();

        harness.IsPartitionCaughtUp(0).ShouldBe(expectedCaughtUp);
    }

    // E.g. a sequence doesn't always list all its messages when it's committed
    [Fact]
    public async Task CommitAsync_ShouldCatchUp_WhenRecordOfOtherPartitionOfSharedChannelWasResolved()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = false
        });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.DeliverEndOfPartitionAsync(1, 1);
        await harness.WaitUntilEndOfPartitionIsReadAsync(1, 1);

        harness.GetContext(1, 0).Incarnation.Ledger.Skip([new KafkaOffset("topic", 1, 0)]);
        await harness.Consumer.CommitAsync(ToKafkaOffset(0));

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        harness.IsPartitionCaughtUp(1).ShouldBeTrue();
    }

    // The offsets of control records aren't polled
    [Fact]
    public async Task EndOfPartition_ShouldCatchUp_WhenNoRecordPrecedesIt()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync(0);

        await harness.DeliverEndOfPartitionAsync(0, 5);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
    }

    [Fact]
    public async Task CommitAsync_ShouldCatchUp_WhenLastRecordIsConsumedAgainAndControlRecordsPrecedeEnd()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 5);
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 0));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        await harness.DeliverAsync((0, 0), (0, 1));

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
    }

    // Resumed on purpose
    [Fact]
    public async Task EndOfPartition_ShouldNotPauseCaughtUpPartitionAgain_WhenItWasResumed()
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();
        harness.Consumer.Resume([LifecycleHarness.ToTopicPartition(0)]);

        await harness.DeliverEndOfPartitionAsync(0, 1);

        harness.Paused.ShouldBeEmpty();
    }

    // Also if its next end is reached while the last message before the known one is still being processed
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler runs before the harness is disposed")]
    public async Task Resume_ShouldKeepPartitionConsumed_WhenLastMessageBeforeEndIsStillProcessed()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (offset, _) =>
        {
            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
            await harness.Consumer.CommitAsync(offset);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Task.WaitAsync(Timeout);
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        harness.Consumer.Resume([LifecycleHarness.ToTopicPartition(0)]);
        await harness.DeliverAsync((0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);

        harness.Paused.ShouldBeEmpty();
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));

        harness.Paused.ShouldBeEmpty();
    }

    // The pause is lifted for the client to look up the offset, which turns out to be past the end. Only the user lets the partition be
    // consumed past its end.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Seek_ShouldPausePartitionAgain_UnlessResumed_WhenLookedUpOffsetIsPastEnd(bool isResumed, bool isEndPolled)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(0, -2001));
        harness.Paused.ShouldBeEmpty();

        if (isResumed)
            harness.Consumer.Resume([partition]);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        if (isEndPolled)
            await harness.DeliverEndOfPartitionAsync(0, 3);
        else
            await harness.DeliverAsync((0, 3));

        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));

        harness.Paused.ShouldBe(isResumed ? [] : [partition]);
    }

    // Otherwise it wouldn't be retried if it failed, since the partition is caught up and paused
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldLeaveMessagePastEndUntilPartitionIsResumed_WhenLookedUpOffsetIsPastEnd()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        ConcurrentQueue<long> handledOffsets = [];
        Gate processing = new();
        harness.OnMessage = async (offset, _) =>
        {
            handledOffsets.Enqueue(offset.Offset);

            if (offset.Offset == 0)
            {
                processing.Started.TrySetResult(true);
                await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
            }
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, -2001));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        harness.Client.ClearReceivedCalls();

        await harness.DeliverAsync((0, 3));
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));

        harness.Paused.ShouldBe([partition]);
        handledOffsets.ShouldBe([0]);
        Received.InOrder(() =>
        {
            harness.Client.Pause(Arg.Is<IEnumerable<TopicPartition>>(partitions => partitions.Single() == partition));
            harness.Client.Seek(ToOffset(0, 3));
        });

        harness.Consumer.Resume([partition]);
        await harness.DeliverAsync((0, 3));
        await LifecycleHarness.WaitUntilAsync(() => handledOffsets.Count == 2);

        harness.Paused.ShouldBeEmpty();
        handledOffsets.ShouldBe([0, 3]);
    }

    [Fact]
    public async Task Start_ShouldSeekMessageLeftPastEnd()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, -2001));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 3));
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        harness.Client.ClearReceivedCalls();

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        harness.Client.Received().Seek(ToOffset(0, 3));
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
    }

    // The last offset before the end is the one of a control record, so the partition isn't paused at the last message
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldNotCatchUp_WhenMessagePastEndIsLeftWhileLastOneIsProcessed()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        Gate processing = new();
        harness.OnMessage = async (offset, _) =>
        {
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
            await harness.Consumer.CommitAsync(offset);
        };
        await harness.StartAsync(0, 1);
        harness.Seek(ToOffset(0, Offset.End));
        await harness.WaitUntilRestartedAsync();
        await harness.PollAsync(() => null);
        await harness.DeliverEndOfPartitionAsync(0, 2);
        harness.Seek(ToOffset(0, 0));
        harness.Consumer.Resume([partition]);
        await harness.WaitUntilRestartedAsync();
        await harness.PollAsync(() => null);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 2));
        await harness.PollAsync(() => null);

        harness.Paused.ShouldBe([partition]);
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        processing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));

        harness.Stored.ShouldBe([ToOffset(0, 1)]);
    }

    // The message is processed anyway
    [Fact]
    public async Task CommitAsync_ShouldCatchUp_WhenOffsetOfLastMessageCannotBeStored()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Stored.ShouldBeEmpty();
    }

    // Without waiting for the channel to be done
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task CommitAsync_ShouldCatchUp_WhenLastMessageIsProcessedAfterSeekToEnd(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = isIndependent
        });
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        bool? isCaughtUpWhenCommitted = null;
        harness.OnMessage = async (offset, _) =>
        {
            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
            harness.GetContext(offset.TopicPartition.Partition, offset.Offset).ReportOutcome(DeliveryOutcome.Committed);
            await harness.Consumer.CommitAsync(offset);
            isCaughtUpWhenCommitted = harness.IsPartitionCaughtUp(0);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(0, 1));

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        release.TrySetResult(true);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        await harness.WaitUntilRestartedAsync();

        isCaughtUpWhenCommitted.ShouldBe(true);
    }

    // The transaction of the message of partition 0 is completed while the channel is still processing the one of partition 1
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task CommitAsync_ShouldNotCatchUp_WhenOtherMessageOfSharedChannelIsProcessedAfterSeekToEnd()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = false
        });
        harness.IsDropped = offset =>
        {
            if (offset.TopicPartition.Partition != 0)
                return false;

            harness.GetContext(0, 0).JoinTransaction(offset);

            return true;
        };
        Gate processing = HoldFirstDelivery(harness, 1, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(0, 1));
        harness.GetContext(0, 0).ReportOutcome(DeliveryOutcome.Committed);
        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 0, 0));

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        processing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
    }

    // Pausing the partition would start the lookup of its end over
    [Fact]
    public async Task Seek_ShouldNotPausePartition_WhenCaughtUpWhileClientLooksUpEnd()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Consumer.Resume([LifecycleHarness.ToTopicPartition(0)]);
        harness.Pauses.Clear();

        harness.Seek(ToOffset(0, Offset.End));
        processing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        await harness.WaitUntilRestartedAsync();

        harness.Pauses.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldKeepPartitionPausedAtEnd_WhenItIsCaughtUp()
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();

        harness.Seek(ToOffset(0, Beginning));
        await harness.WaitUntilRestartedAsync();

        harness.Resumes.ShouldBeEmpty();
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
    }

    // Caught up and resumed by the user, while partition 1 is still catching up
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Seek_ShouldPausePartitionAtEndAgain_WhenCaughtUpPartitionIsReplayed(bool isResumedAfterSeek)
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);

        if (!isResumedAfterSeek)
            harness.Consumer.Resume([partition]);

        harness.Seek(ToOffset(0, 0));

        if (isResumedAfterSeek)
            harness.Consumer.Resume([partition]);

        await harness.WaitUntilRestartedAsync();
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);

        harness.Paused.ShouldBe([partition]);

        // Once the messages are processed again it stays paused, like the first time
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2 && harness.IsPartitionCaughtUp(0));
        harness.Seek(ToOffset(0, 0));
        await harness.WaitUntilRestartedAsync();

        harness.Paused.ShouldBe([partition]);
    }

    // Control records precede the end, which only the client reports
    [Fact]
    public async Task EndOfPartition_ShouldPausePartitionAgain_WhenCaughtUpPartitionIsReplayed()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0, 1);
        await harness.DeliverEndOfPartitionAsync(0, 3);
        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        harness.Seek(ToOffset(0, 0));
        harness.Consumer.Resume([partition]);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0));
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverEndOfPartitionAsync(0, 3);

        harness.Paused.ShouldBe([partition]);
    }

    // Otherwise the message that is retried wouldn't be consumed again
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler runs before the harness is disposed")]
    public async Task Rollback_ShouldResumePartitionPausedAtEnd_WhenCaughtUpPartitionIsReplayed()
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        harness.Seek(ToOffset(0, 0));
        harness.Consumer.Resume([partition]);
        await harness.WaitUntilRestartedAsync();
        Gate processing = new();
        TaskCompletionSource<bool> rolledBack = NewSignal();
        harness.OnMessage = async (offset, _) =>
        {
            harness.OnMessage = null;
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
            await harness.Consumer.RollbackAsync(offset);
            rolledBack.TrySetResult(true);
        };
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        harness.Paused.ShouldBe([partition]);

        processing.Release.TrySetResult(true);
        await rolledBack.Task.WaitAsync(Timeout);
        await harness.WaitUntilRestartedAsync();

        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Paused.ShouldBe([partition]);
    }

    // The user wants the messages that follow the end, also after the ones before it are consumed again
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler runs before the harness is disposed")]
    public async Task Rollback_ShouldNotPausePartitionAgain_WhenItWasResumedAtEnd(bool isResumedBeforeRollback)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        Gate processing = new();
        TaskCompletionSource<bool> rolledBack = NewSignal();
        harness.OnMessage = async (offset, _) =>
        {
            harness.OnMessage = null;
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
            await harness.Consumer.RollbackAsync(offset);
            rolledBack.TrySetResult(true);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        harness.Paused.ShouldBe([partition]);

        if (isResumedBeforeRollback)
            harness.Consumer.Resume([partition]);

        processing.Release.TrySetResult(true);
        await rolledBack.Task.WaitAsync(Timeout);
        await harness.WaitUntilRestartedAsync();
        harness.Paused.ShouldBeEmpty();

        if (!isResumedBeforeRollback)
            harness.Consumer.Resume([partition]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Paused.ShouldBeEmpty();
    }

    // The offsets relative to the end are looked up by the client, and the actual one is known only once a record is polled
    [Theory]
    [InlineData(-1, true)] // End
    [InlineData(-1, false)]
    [InlineData(-2000, true)] // Tail(0)
    [InlineData(-2000, false)]
    [InlineData(-2001, true)]
    [InlineData(1, true)]
    public async Task Seek_ShouldNotPausePartitionAgain_WhenItWasResumedAndOffsetIsPastEnd(long soughtOffset, bool isResumedBeforeSeek)
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);

        if (isResumedBeforeSeek)
        {
            harness.Consumer.Resume([partition]);
            await harness.DeliverAsync((0, 1));
            await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);
        }

        harness.Seek(ToOffset(0, soughtOffset));
        harness.Consumer.Resume([partition]);
        await harness.WaitUntilRestartedAsync();

        if (soughtOffset == -2001)
            await harness.DeliverAsync((0, 1));

        await harness.DeliverEndOfPartitionAsync(0, 2);

        harness.Paused.ShouldBeEmpty();
    }

    // The partition might still be empty
    [Theory]
    [InlineData(-2)] // Beginning
    [InlineData(-2001)]
    [InlineData(0)]
    public async Task Seek_ShouldNotPausePartitionAgain_WhenItIsEmptyAndResumed(long soughtOffset)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        await harness.StartAsync(0, 1);
        await harness.DeliverEndOfPartitionAsync(0, 0);
        harness.Consumer.Resume([LifecycleHarness.ToTopicPartition(0)]);

        harness.Seek(ToOffset(0, soughtOffset));
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverEndOfPartitionAsync(0, 0);
        await harness.DeliverAsync((0, 0));

        harness.Paused.ShouldBeEmpty();
    }

    // The first message of a partition that was empty doesn't precede its end
    [Theory]
    [InlineData(-2, false)] // Beginning
    [InlineData(-2, true)]
    [InlineData(-2001, false)]
    [InlineData(-2001, true)]
    [InlineData(0, false)]
    public async Task Seek_ShouldNotPausePartitionAgain_WhenItWasEmptyAndResumed(long soughtOffset, bool isRecordPolledBeforeRestart)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0, 1);
        await harness.DeliverEndOfPartitionAsync(0, 0);
        harness.Paused.ShouldBe([partition]);
        harness.Consumer.Resume([partition]);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(0, soughtOffset));

        // The result of the poll that was running during the seek could be an old one
        await harness.PollAsync(() => null);

        // No channel can take it yet
        if (isRecordPolledBeforeRestart)
            await harness.DeliverAsync((0, 0));

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);

        harness.Paused.ShouldBeEmpty();
    }

    // Only the first polled record tells whether the looked up offset precedes the end
    [Theory]
    [InlineData(-2, false)] // Beginning
    [InlineData(-2, true)]
    [InlineData(-2003, false)]
    [InlineData(-2003, true)]
    [InlineData(0, false)]
    public async Task Seek_ShouldPausePartitionAgain_WhenItWasResumedAndOffsetPrecedesEnd(
        long soughtOffset,
        bool isRecordPolledBeforeRestart)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        harness.Paused.ShouldBe([partition]);
        harness.Consumer.Resume([partition]);
        Gate processing = HoldFirstDelivery(harness, 0, 2);
        await harness.DeliverAsync((0, 2));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Paused.ShouldBeEmpty();

        harness.Seek(ToOffset(0, soughtOffset));

        // The result of the poll that was running during the seek could be an old one
        await harness.PollAsync(() => null);

        // No channel can take it yet
        if (isRecordPolledBeforeRestart)
            await harness.DeliverAsync((0, 0));

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0));
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        harness.Paused.ShouldBe([partition]);
    }

    // The client looks up the offset only if the partition isn't paused
    [Theory]
    [InlineData(-2, true)] // Beginning
    [InlineData(-2002, true)]
    [InlineData(-2000, true)]
    [InlineData(-1, false)] // End
    public async Task Seek_ShouldResumePartitionPausedAtEnd_WhenItMustBeReadAgain(long soughtOffset, bool expectedResumed)
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader(CatchUpMode.Disconnect);
        await harness.StartAsync(0, 1);
        await PollLifecycleRecordsAndEndAsync(harness, 3);
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Client.ClearReceivedCalls();

        harness.Seek(ToOffset(0, soughtOffset));
        await harness.WaitUntilRestartedAsync();

        // Resuming the partition after the seek would start the lookup over
        GetNativeCalls(harness).ShouldBe(expectedResumed ? ["Resume", "Seek"] : ["Seek"]);
        harness.Paused.ShouldBe(expectedResumed ? [] : [LifecycleHarness.ToTopicPartition(0)]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldKeepPartitionPausedAtEnd_WhenClientFailsToSeek()
    {
        await using LifecycleHarness harness = CreateLifecycleHarnessWithHeldReader(CatchUpMode.Disconnect);
        await harness.StartAsync(0, 1);
        await PollLifecycleRecordsAndEndAsync(harness, 3);
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Throw(new KafkaException(ErrorCode.Local_State));

        Action act = () => harness.Consumer.Seek(ToOffset(0, Beginning));

        act.ShouldThrow<KafkaException>();
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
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

    [Fact]
    public async Task Resume_ShouldLetPartitionBeConsumedPastEnd_WhenOtherPartitionCannotBeResumed()
    {
        await using LifecycleHarness harness = await StartLifecycleHarnessWithCaughtUpPartitionAsync();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        TopicPartition unknownPartition = LifecycleHarness.ToTopicPartition(42);
        harness.Client
            .When(client => client.Resume(Arg.Is<IEnumerable<TopicPartition>>(partitions => partitions.Contains(unknownPartition))))
            .Do(_ => throw new TopicPartitionException(
            [
                new TopicPartitionError(partition, new Error(ErrorCode.NoError)),
                new TopicPartitionError(unknownPartition, new Error(ErrorCode.Local_UnknownPartition))
            ]));

        Should.Throw<TopicPartitionException>(() => harness.Consumer.Resume([partition, unknownPartition]));
        await harness.DeliverAsync((0, 1));

        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);
        harness.Paused.ShouldBeEmpty();
    }

    // The pause is lifted for the client to look up the offset, and restored when the seek fails
    [Theory]
    [InlineData(-2)]
    [InlineData(-2001)]
    public async Task Seek_ShouldLeaveMessagePastEnd_WhenPolledWhileSeekFails(long soughtOffset)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await PollLifecycleRecordsAndEndAsync(harness, 1);
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        bool isFailing = true;
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ =>
        {
            if (isFailing)
                throw new KafkaException(ErrorCode.Local_State);
        });

        await harness.PollAsync(() =>
        {
            Should.Throw<KafkaException>(() => harness.Consumer.Seek(new TopicPartitionOffset("topic", 0, soughtOffset)));
            isFailing = false;
            harness.Resumes.ShouldNotBeEmpty();

            return new ConsumeResult<byte[]?, byte[]?>
            {
                TopicPartitionOffset = new TopicPartitionOffset("topic", 0, 1),
                Message = new Message<byte[]?, byte[]?> { Value = [1], Headers = [] }
            };
        });
        await harness.PollAsync(() => null);

        harness.Seeks.Last().ShouldBe(new TopicPartitionOffset("topic", 0, 1));
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        processing.Release.TrySetResult(true);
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
    private static LifecycleHarness CreateLifecycleHarnessWithHeldReader(CatchUpMode mode = CatchUpMode.KeepConsuming) =>
        new(configuration => configuration with { CatchUpMode = mode })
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

    private static KafkaOffset ToKafkaOffset(long offset) => new("topic", 0, offset);
}
