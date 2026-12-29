// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

[SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
public partial class KafkaConsumerTests
{
    private const string ChannelStoppingLog = "Stopping processing loop of channel";

    private const string ConsumeLoopStoppedLog = "Consume loop stopped";

    private const string PolledMessageDroppedLog = "Dropping message";

    private const string RestartFailedLog = "Error occurred (re)starting";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPolledResult_ShouldDropResult_WhenPartitionIsNotAssigned(bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);

        await harness.PollAsync(() => CreatePolledResult(1, 0, isEndOfPartition));
        await harness.PollAsync(() => null);

        harness.HasLog(PolledMessageDroppedLog).ShouldBeTrue();
        harness.Handled.ShouldBeEmpty();
        harness.Pauses.ShouldBeEmpty();
        harness.Seeks.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DispatchPolledResult_ShouldDropResultAndSeekAgain_WhenChannelWasStartedDuringPoll(bool isEndOfPartition, bool isStopped)
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        // The result is fetched before the partition is sought, but returned afterwards
        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> releasePoll = NewSignal();
        Task pendingPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            releasePoll.Task.Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 1, isEndOfPartition);
        });

        try
        {
            await polling.Task.WaitAsync(Timeout);
            await harness.Consumer.RollbackAsync(harness.Handled.Single());
            gate.Release.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);

            if (isStopped)
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releasePoll.TrySetResult(true);
            await pendingPoll;
        }

        // The stopped consumer leaves the seek to the next start
        if (isStopped)
        {
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
            harness.Seeks.ShouldHaveSingleItem();
            await harness.StartAgainAsync();
        }
        else
        {
            await harness.PollAsync(() => null);
        }

        harness.HasLog(PolledMessageDroppedLog).ShouldBeTrue();
        harness.Seeks.ShouldBe([ToOffset(0, 0), ToOffset(0, 0)]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 0L, 1L]);
        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 2)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task DispatchPolledResult_ShouldAcceptRecord_WhenPartitionIsReassignedAfterChannelWasStartedDuringPoll()
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> releasePoll = NewSignal();
        Task pendingPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            releasePoll.Task.Wait(Timeout).ShouldBeTrue();

            harness.Revoke(0);
            harness.AssignOffsets([ToOffset(0, 5)]);

            return CreatePolledResult(0, 5);
        });

        try
        {
            await polling.Task.WaitAsync(Timeout);
            await harness.Consumer.RollbackAsync(harness.Handled.Single());
            gate.Release.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);
        }
        finally
        {
            releasePoll.TrySetResult(true);
            await pendingPoll;
        }

        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 5L]);
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPolledResult_ShouldPausePartition_WhenChannelIsEnding(bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        // Resumed by the user while the channel is ending, the partition is fetched again
        harness.Consumer.Resume([LifecycleHarness.ToTopicPartition(0)]);
        await harness.PollAsync(() => CreatePolledResult(0, 1, isEndOfPartition));
        await harness.PollAsync(() => null);

        harness.HasLog(PolledMessageDroppedLog).ShouldBeTrue();
        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Seeks.ShouldBeEmpty();

        gate.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Paused.ShouldBeEmpty();
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        // The dropped end isn't notified, since the client reports it again
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        await harness.DeliverEndOfPartitionAsync(0, 2);
        harness.IsPartitionCaughtUp(0).ShouldBeTrue();

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 0L, 1L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPolledResult_ShouldDropResultWithoutPausing_WhenConsumerIsStopping(bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        // The consumer is stopped while the result is being returned
        TaskCompletionSource<bool> polling = NewSignal();
        TaskCompletionSource<bool> releasePoll = NewSignal();
        Task lastPoll = harness.PollAsync(() =>
        {
            polling.TrySetResult(true);
            releasePoll.Task.Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 1, isEndOfPartition);
        });

        try
        {
            await polling.Task.WaitAsync(Timeout);
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releasePoll.TrySetResult(true);
            await lastPoll;
        }

        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));

        harness.HasLog(PolledMessageDroppedLog).ShouldBeTrue();
        harness.Handled.ShouldHaveSingleItem();
        harness.Pauses.ShouldBeEmpty();

        // The dropped record isn't lost, nor committed past
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe(isEndOfPartition ? [] : [ToOffset(0, 1)]);

        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The consumer is flagged as stopping before its channels are ended: a record processed in between would be committed past the dropped one
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DispatchPolledResult_ShouldDropEveryResult_WhenConsumerIsStoppingAndChannelWasStartedDuringPoll(
        bool isIndependent,
        bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = isIndependent,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        // The restart seeks back to the record during the poll that returns it, or the end of the partition
        Gate poll = new();
        Task pendingPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, isEndOfPartition ? 1 : 0, isEndOfPartition);
        });
        await poll.Started.Task.WaitAsync(Timeout);
        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        processing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);

        Gate stop = HoldStop(harness);
        Task stopping = Task.Run(() => harness.Consumer.StopAsync(false).AsTask());

        try
        {
            await stop.Started.Task.WaitAsync(Timeout);
            poll.Release.TrySetResult(true);
            await pendingPoll;
            await harness.DeliverAsync((0, 1));
        }
        finally
        {
            poll.Release.TrySetResult(true);
            stop.Release.TrySetResult(true);
        }

        await stopping.WaitAsync(Timeout);

        harness.Logs.Count(log => log.StartsWith(PolledMessageDroppedLog, StringComparison.Ordinal)).ShouldBe(2);

        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 0), ToOffset(0, 0)]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 0L, 1L]);
        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 2)]);

        // Reported again after being sought
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    // The client doesn't report the end of the partition again after the next start, which has nothing to seek
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DispatchPolledResult_ShouldHandOverEndOfPartition_WhenConsumerIsStoppingAndChannelIsStillLive(
        bool isIndependent,
        bool waitUntilStopped)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = isIndependent,
            EnablePartitionEof = true,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        Func<int> getEndsCount = CountEndOfPartitionCallbacks(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        Gate stop = HoldStop(harness);
        Task stopping = Task.Run(() => harness.Consumer.StopAsync(waitUntilStopped).AsTask());

        try
        {
            await stop.Started.Task.WaitAsync(Timeout);
            await harness.DeliverEndOfPartitionAsync(0, 1);
            await LifecycleHarness.WaitUntilAsync(() => getEndsCount() == 1);
        }
        finally
        {
            stop.Release.TrySetResult(true);
        }

        await stopping.WaitAsync(Timeout);
        await harness.StartAgainAsync();

        getEndsCount().ShouldBe(1);
        harness.Seeks.ShouldBeEmpty();
        await LifecycleHarness.WaitUntilAsync(() => harness.CaughtUpCallback.ReceivedCalls().Any());
        await harness.CaughtUpCallback.Received(1).OnConsumerCaughtUpAsync(harness.Consumer);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPolledResult_ShouldDropEndOfPartition_WhenConsumerStopsWhileWaitingForRoom(bool waitUntilStopped)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            BackpressureLimit = 1,
            EnablePartitionEof = true,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        Func<int> getEndsCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverAsync((0, 1));

        Gate stop = HoldStop(harness);
        Task stopping = Task.Run(() => harness.Consumer.StopAsync(waitUntilStopped).AsTask());

        try
        {
            await stop.Started.Task.WaitAsync(Timeout);

            // The queue is full: the consume loop waits for room
            await harness.PollAsync(() => CreatePolledResult(0, 2, true));
            stop.Release.TrySetResult(true);

            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
            harness.HasLog(PolledMessageDroppedLog).ShouldBeTrue();
        }
        finally
        {
            stop.Release.TrySetResult(true);
            processing.Release.TrySetResult(true);
        }

        await stopping.WaitAsync(Timeout);
        await harness.StartAgainAsync();

        getEndsCount().ShouldBe(0);
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        await harness.DeliverAsync((0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await LifecycleHarness.WaitUntilAsync(() => getEndsCount() == 1);
        await LifecycleHarness.WaitUntilAsync(() => harness.CaughtUpCallback.ReceivedCalls().Any());

        await harness.CaughtUpCallback.Received(1).OnConsumerCaughtUpAsync(harness.Consumer);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPolledResult_ShouldNotBlockConsumeLoop_WhenChannelEndsWhileWaitingForRoom(bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { BackpressureLimit = 1 });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        // The queue is full: the consume loop waits for room
        await harness.DeliverAsync((0, 1));
        await harness.PollAsync(() => CreatePolledResult(0, 2, isEndOfPartition));
        Task nextPoll = harness.PollAsync(() => null);
        nextPoll.IsCompleted.ShouldBeFalse();

        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        await nextPoll;

        // The other partitions are consumed even if the processing of the ended channel isn't completed yet
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        harness.Seeks.ShouldBeEmpty();

        gate.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);
        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);

        harness.Handled.Where(offset => offset.TopicPartition.Partition.Value == 0).Select(offset => offset.Offset.Value).ShouldBe([0L, 0L, 1L]);
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The position moved by the user isn't moved back to the record that no channel takes
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPolledResult_ShouldNotTrackRecordAgain_WhenPartitionIsSoughtWhileWaitingForRoom(bool isStopped)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            BackpressureLimit = 1,
            ProcessPartitionsIndependently = false
        });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        // The queue is full: the consume loop waits for room
        await harness.DeliverAsync((0, 1));
        await harness.PollAsync(() => CreatePolledResult(0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.GetLastPolledOffset(0) == 2);
        harness.Consumer.Seek(ToOffset(0, 7));

        if (isStopped)
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        else
            await harness.Consumer.RollbackAsync(harness.Handled.Single());

        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(PolledMessageDroppedLog));
        gate.Release.TrySetResult(true);

        if (isStopped)
            await harness.StartAgainAsync();
        else
            await harness.WaitUntilRestartedAsync();

        // The number of seeks depends on whether the channel is started by its restart or by the consume loop
        harness.Seeks.Count.ShouldBeGreaterThan(1);
        harness.Seeks.ShouldAllBe(offset => offset == ToOffset(0, 7));
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("stop", false)]
    [InlineData("stop", true)]
    [InlineData("restart", false)]
    [InlineData("restart", true)]
    [InlineData("revocation", false)]
    [InlineData("revocation", true)]
    [InlineData("reassignment", false)]
    [InlineData("reassignment", true)]
    public async Task Restart_ShouldStartAtMostOneChannel_WhenOvertaken(string overtakingEvent, bool isLoadingStoredOffsets)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings()
        });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        KafkaOffset[] handled = [.. harness.Handled];
        PartitionChannel channel = harness.GetChannel(0);
        await harness.Consumer.CommitAsync(handled[0]);

        // The stored offsets are loaded after a failed commit only
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(handled[1]).AsTask());
        harness.BeforeStore = null;

        // The restart is overtaken either before the processing is completed or while loading the stored offsets
        if (isLoadingStoredOffsets)
        {
            harness.BeforeGetStore = () =>
            {
                harness.BeforeGetStore = null;
                Overtake();
            };
        }
        else
        {
            harness.OnLog = log =>
            {
                if (!log.StartsWith(ChannelStoppingLog, StringComparison.Ordinal))
                    return;

                harness.OnLog = null;
                Overtake();
            };
        }

        await harness.Consumer.RollbackAsync(handled[1]);

        channel.IsEnding.ShouldBeTrue();
        await LifecycleHarness.WaitUntilAsync(() => !harness.Channels.GetRegisteredChannels().Contains(channel));

        // Logged by the last step of the outdated restart. If the consumer is started again, the channel is replaced either by its restart or
        // by the new consume loop.
        if (overtakingEvent != "restart")
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(RollbackRestartSkippedLog));

        if (overtakingEvent is "stop" or "revocation")
        {
            harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
            harness.Seeks.ShouldBeEmpty();

            return;
        }

        await harness.WaitUntilRestartedAsync();

        PartitionChannel replacement = harness.Channels.GetRegisteredChannels().ShouldHaveSingleItem();
        replacement.IsEnding.ShouldBeFalse();
        harness.Paused.ShouldBeEmpty();

        // The new assignment starts from its own offset
        harness.Seeks.ShouldBe(overtakingEvent == "restart" ? [ToOffset(0, 1)] : []);

        await harness.DeliverAsync((0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 5);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 2L, 1L, 2L]);
        harness.Channels.GetRegisteredChannels().ShouldHaveSingleItem().ShouldBeSameAs(replacement);
        harness.HasLog(RestartFailedLog).ShouldBeFalse();

        void Overtake()
        {
            switch (overtakingEvent)
            {
                case "stop":
                    harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
                    break;
                case "restart":
                    harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
                    harness.Consumer.StartAsync().AsTask().Wait(Timeout).ShouldBeTrue();
                    break;
                case "revocation":
                    harness.Revoke(0);
                    break;
                default:
                    harness.Revoke(0);
                    harness.AssignOffsets([ToOffset(0, 1)]);
                    break;
            }
        }
    }

    // The stop can have interrupted the processing of the records preceding the rolled back one
    [Fact]
    public async Task Restart_ShouldSeekToFirstUncommittedRecord_WhenConsumerIsStoppedAndStartedAfterRollback()
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (offset, _) =>
        {
            if (offset.Offset != 1)
                return;

            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await processing.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        await harness.Consumer.RollbackAsync(harness.Handled.Last());
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Only the new loop can poll once the previous one stopped, and it reads the assignment before its first poll
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        await harness.PollAsync(() => null);

        // Replaced only once the processing is completed
        harness.GetChannel(0).ShouldBeSameAs(channel);
        harness.Seeks.ShouldBeEmpty();

        release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Stored.ShouldBeEmpty();
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 4);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 0L, 1L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Restart_ShouldNotLoadStoredOffsets_WhenConsumerIsStoppedAndStartedMeanwhile()
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (offset, _) =>
        {
            if (offset.Offset != 1)
                return;

            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await processing.Task.WaitAsync(Timeout);
        KafkaOffset failedOffset = harness.Handled.First();
        PartitionChannel channel = harness.GetChannel(0);

        harness.SetStoredOffsets(new KafkaOffset("topic", 0, 0));
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(failedOffset).AsTask());
        harness.BeforeStore = null;

        bool isLoaded = false;
        harness.BeforeGetStore = () => isLoaded = true;

        await harness.Consumer.RollbackAsync(failedOffset);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Only the new loop can poll once the previous one stopped, and it reads the assignment before its first poll
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        await harness.PollAsync(() => null);

        // Left to its restart by the new consume loop
        harness.GetChannel(0).ShouldBeSameAs(channel);

        release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.GetChannel(0).ShouldNotBeSameAs(channel);
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);
        isLoaded.ShouldBeFalse();
        harness.HasLog(RestartFailedLog).ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task Restart_ShouldTriggerReconnect_WhenSeekFailsAfterConsumerIsStoppedAndStarted()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        TaskCompletionSource<bool> reconnected = NewSignal();
        harness.Client.ReconnectAsync().Returns(_ =>
        {
            reconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ => throw new KafkaException(ErrorCode.Local_State));

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // The new consume loop leaves the partition to the restart of the channel, whose processing isn't completed yet
        await harness.PollAsync(() => null);
        processing.Release.TrySetResult(true);
        await reconnected.Task.WaitAsync(Timeout);

        _ = harness.Client.Received(1).ReconnectAsync();
        harness.Seeks.ShouldHaveSingleItem();
        harness.Errors.ShouldHaveSingleItem().ShouldStartWith(RestartFailedLog);
    }

    // The store is usually a database, which can be slow or unavailable
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Start_ShouldReplaceStoppedChannel_WhenItsRestartIsLoadingStoredOffsets(bool waitUntilStopped, bool isLoadFailing)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        await harness.StartAsync(0);
        Gate loading = await RestartLoadingStoredOffsetsAsync(harness, isLoadFailing);
        PartitionChannel replacement;

        try
        {
            await harness.Consumer.StopAsync(waitUntilStopped).AsTask().WaitAsync(Timeout);
            await harness.StartAgainAsync();
            replacement = harness.GetChannel(0);

            // The stored offsets aren't skipped after a stop
            harness.Seeks.ShouldBe([ToOffset(0, 1)]);

            await harness.DeliverAsync((0, 1));
            await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        }
        finally
        {
            loading.Release.TrySetResult(true);
        }

        // Logged by the last step of the outdated restart
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(RollbackRestartSkippedLog));

        harness.Channels.GetRegisteredChannels().ShouldHaveSingleItem().ShouldBeSameAs(replacement);
        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 1L]);
        harness.Seeks.ShouldHaveSingleItem();
        harness.HasLog(RestartFailedLog).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_ShouldNotDependOnStoredOffsets_WhenConsumerIsRestartedWhileLoadingThem(bool isLoadFailing)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        await harness.StartAsync(0);
        Gate loading = await RestartLoadingStoredOffsetsAsync(harness, isLoadFailing);
        PartitionChannel channel = harness.GetChannel(0);

        // The new consume loop can't replace the channel until the previous one exits
        Gate poll = new();
        Task pendingPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return null;
        });

        try
        {
            await poll.Started.Task.WaitAsync(Timeout);
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            loading.Release.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => !harness.Channels.GetRegisteredChannels().Contains(channel));

            // Logged by the last step of the failed restart, after deciding whether to reconnect
            if (isLoadFailing)
                await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(RollbackRestartSkippedLog));
        }
        finally
        {
            loading.Release.TrySetResult(true);
            poll.Release.TrySetResult(true);
        }

        await pendingPoll;
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        await harness.WaitUntilRestartedAsync();

        harness.HasLog(RestartFailedLog).ShouldBeFalse();
        harness.Seeks.ShouldBe([ToOffset(0, 1)]);

        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 1L]);
    }

    [Fact]
    public async Task OnPartitionsAssigned_ShouldReplaceStoppedSharedChannel_WhenItsRestartIsLoadingStoredOffsets()
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true) with
        {
            ProcessPartitionsIndependently = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        await harness.StartAsync(0);
        Gate loading = await RestartLoadingStoredOffsetsAsync(harness, false);
        PartitionChannel channel = harness.GetChannel(0);
        PartitionChannel? replacement = null;

        // The previous consume loop is still in the callback when the consumer is started again
        Gate poll = new();
        Task rebalance = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();
            harness.AssignOffsets([ToOffset(1, 0)]);
            replacement = harness.GetChannel(1);

            return null;
        });

        try
        {
            await poll.Started.Task.WaitAsync(Timeout);
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            poll.Release.TrySetResult(true);
            await rebalance;

            replacement.ShouldNotBeSameAs(channel);
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
            await harness.DeliverAsync((1, 0), (0, 1));
            await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 4);
        }
        finally
        {
            poll.Release.TrySetResult(true);
            loading.Release.TrySetResult(true);
        }

        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(RollbackRestartSkippedLog));

        harness.Channels.GetRegisteredChannels().ShouldHaveSingleItem().ShouldBeSameAs(replacement);
        harness.Seeks.ShouldBe([ToOffset(0, 1), ToOffset(1, 0)]);
        harness.HasLog(RestartFailedLog).ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task Restart_ShouldReconnectOnlyOnceProcessingIsCompleted_WhenLoggerFails()
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        bool isReconnectedWhileProcessing = false;
        TaskCompletionSource<bool> reconnected = NewSignal();
        harness.Client.ReconnectAsync().Returns(_ =>
        {
            isReconnectedWhileProcessing = !gate.Release.Task.IsCompleted;
            reconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);
        TaskCompletionSource<bool> loggerFailed = NewSignal();
        harness.OnLog = log =>
        {
            if (!log.StartsWith(ChannelStoppingLog, StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            loggerFailed.TrySetResult(true);

            throw new InvalidOperationException("The logger failed.");
        };

        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        await loggerFailed.Task.WaitAsync(Timeout);

        // Unregistered only once its processing is completed: the failed restart waits for it
        await LifecycleHarness.WaitUntilAsync(() => LifecycleHarness.IsAwaited(channel.Incarnation!.Dead));
        harness.Channels.GetRegisteredChannels().ShouldHaveSingleItem().ShouldBeSameAs(channel);
        channel.IsEnding.ShouldBeTrue();

        gate.Release.TrySetResult(true);
        await reconnected.Task.WaitAsync(Timeout);

        isReconnectedWhileProcessing.ShouldBeFalse();
        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
        harness.Errors.ShouldHaveSingleItem().ShouldStartWith(RestartFailedLog);
    }

    [Theory]
    [InlineData("rollback", false)]
    [InlineData("rollback", true)]
    [InlineData("restart", false)]
    [InlineData("restart", true)]
    public async Task Restart_ShouldReadPartitionAssignedMeanwhile_WhenSharingOneChannel(string ending, bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        if (ending == "rollback")
        {
            await harness.Consumer.RollbackAsync(harness.Handled.Single());
        }
        else
        {
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        }

        // The callback doesn't wait for the processing, and nothing can take what is polled from the partition until it's completed
        await harness.PollAsync(() =>
        {
            harness.AssignOffsets([ToOffset(1, 0)]);

            return null;
        });
        await harness.PollAsync(() => CreatePolledResult(1, 0, isEndOfPartition));
        await harness.PollAsync(() => null);

        harness.Handled.ShouldHaveSingleItem();
        harness.Paused.ShouldContain(LifecycleHarness.ToTopicPartition(1));

        gate.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // The end of the partition is reported again once it's resumed, the record after the seek
        harness.Paused.ShouldBeEmpty();
        harness.Seeks.ShouldBe(isEndOfPartition ? [ToOffset(0, 0)] : [ToOffset(0, 0), ToOffset(1, 0)], true);

        await harness.DeliverAsync((1, 0), (0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.HandlerCommits.Select(offset => offset.TopicPartition.Partition.Value).ShouldBe([1, 0]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldPauseOnlyPartitionsKnownToClient_WhenAnotherOneIsBeingAssigned()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        // The client knows the partition once the callback returns
        await harness.PollAsync(() =>
        {
            harness.PartitionBeingAssigned = LifecycleHarness.ToTopicPartition(1);
            harness.AssignOffsets([ToOffset(1, 0)]);
            harness.Consumer.RollbackAsync(harness.Handled.Single()).AsTask().Wait(Timeout).ShouldBeTrue();
            harness.PartitionBeingAssigned = null;

            return null;
        });

        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        gate.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 0)]);
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        await harness.DeliverAsync((1, 0), (0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldRestartReading_WhenPauseFails()
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        harness.BeforePause = () =>
        {
            harness.BeforePause = null;

            throw new KafkaException(ErrorCode.Local_State);
        };

        await harness.Consumer.RollbackAsync(harness.Handled.Single()).AsTask().WaitAsync(Timeout);
        gate.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 0)]);
        harness.Resumes.ShouldBeEmpty();

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldPreventFollowingRecordsFromBeingCommitted_WhenAssignmentWasForgotten()
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await gate.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        // The client dropped the whole assignment because a rebalance callback failed: the partition wasn't revoked
        harness.Consumer.TryHandleRebalanceFailure(new InvalidOperationException("test")).ShouldBeFalse();
        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        channel.IsEnding.ShouldBeTrue();
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);

        harness.Handled.ShouldHaveSingleItem();
        harness.Stored.ShouldBeEmpty();
        harness.Pauses.ShouldBeEmpty();
        harness.Seeks.ShouldBeEmpty();

        harness.Consumer.ResetAssignment([]); // By the reconnection
        await harness.PollAsync(() =>
        {
            harness.AssignOffsets([ToOffset(0, 0)]);

            return null;
        });
        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 0L, 1L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rollback_ShouldPreventFollowingRecordsFromBeingCommitted_WhenStopIsRequested()
    {
        await using LifecycleHarness harness = new();
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await gate.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        // The state of an accepted stop request that isn't carried out yet
        harness.Consumer.CancelProcessingTokenForTest();
        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        channel.IsEnding.ShouldBeTrue();
        gate.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);

        harness.Handled.ShouldHaveSingleItem();
        harness.Stored.ShouldBeEmpty();

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 0)]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 0L, 1L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldSeekToRecord_WhenConsumerIsStoppedRightAfterStart(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = isIndependent });
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // The first record polled after the start is returned when the consumer is already stopped
        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 1);
        });
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Logs.Count(log => log.StartsWith(ConsumeLoopStoppedLog, StringComparison.Ordinal)) == 2);

        harness.Handled.ShouldHaveSingleItem();

        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 1)]);

        await harness.DeliverAsync((0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 2L]);
        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 2), ToOffset(0, 3)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnPartitionsRevoked_ShouldWaitForProcessing_WhenConsumerWasRestartedMeanwhile(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = isIndependent });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Only the new loop can poll once the previous one stopped, and it reads the assignment before its first poll
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        await harness.PollAsync(() => null);

        bool isRevoked = false;
        bool isRevokedWhileProcessing = false;
        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);
            isRevokedWhileProcessing = !gate.Release.Task.IsCompleted;
            isRevoked = true;

            return null;
        });

        // The next owner of the partition can process its messages as soon as the callback returns
        await LifecycleHarness.WaitUntilAsync(() => isRevoked || IsRevocationWaiting(channel));
        gate.Release.TrySetResult(true);
        await rebalance;

        isRevokedWhileProcessing.ShouldBeFalse();
        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
        harness.Handled.ShouldHaveSingleItem();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnPartitionsRevoked_ShouldCancelReadingBeforePausingRetainedPartitions()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        await harness.StartAsync(0, 1);
        ChannelIncarnation incarnation = harness.GetChannel(0).Incarnation.ShouldNotBeNull();
        bool? isEndingWhenPausing = null;
        harness.BeforePause = () => isEndingWhenPausing ??= incarnation.IsEnding;

        await harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        isEndingWhenPausing.ShouldBe(true);
        incarnation.IsPartitionTakenAway.ShouldBeTrue();

        await harness.WaitUntilRestartedAsync();
        harness.GetChannel(1).Incarnation.ShouldNotBeNull().IsPartitionTakenAway.ShouldBeFalse();
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(1)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnPartitionsRevoked_ShouldWaitForProcessingAndCommit_WhenPausingRetainedPartitionsFails()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = false,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        // E.g. the client starts disconnecting right before the pause
        harness.BeforePause = () =>
        {
            harness.BeforePause = null;

            throw new KafkaException(ErrorCode.Local_State);
        };

        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);
            gate.Release.Task.IsCompleted.ShouldBeTrue();

            return null;
        });

        await LifecycleHarness.WaitUntilAsync(() => IsRevocationWaiting(channel));
        harness.Client.ClearReceivedCalls();
        gate.Release.TrySetResult(true);
        await rebalance;

        harness.Client.Received(1).Commit();

        // The retained partition is read again
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnPartitionsRevoked_ShouldNotWaitForSlot_WhenParallelismIsLimited()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            MaxDegreeOfParallelism = 1,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        // The only slot is taken by the other partition
        await harness.DeliverAsync((1, 0));

        await harness.PollAsync(() =>
        {
            harness.Revoke(1);

            return null;
        });

        gate.Release.Task.IsCompleted.ShouldBeFalse();
        harness.Handled.ShouldHaveSingleItem();
        harness.Channels.GetRegisteredChannels().ShouldHaveSingleItem().TopicPartition.ShouldBe(LifecycleHarness.ToTopicPartition(0));

        gate.Release.TrySetResult(true);
        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback ends before the registration is disposed")]
    public async Task OnPartitionsRevoked_ShouldNotProcessRecord_WhenSlotIsReleasedWhileReadingIsBeingCanceled()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            MaxDegreeOfParallelism = 1,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate gate = HoldFirstDelivery(harness, 0, 0);

        // The last partition keeps the parallelism limited after the revocation
        await harness.StartAsync(0, 1, 2);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);

        await harness.DeliverAsync((1, 0));
        PartitionChannel channel = harness.GetChannel(1);
        await LifecycleHarness.WaitUntilAsync(() => harness.IsReaderWaitingForSlot);

        // Registered last, it runs before the callback that cancels the wait for the slot
        using ManualResetEventSlim releaseCancellation = new();
        TaskCompletionSource<bool> cancellationStarted = NewSignal();
        await using CancellationTokenRegistration registration = channel.ReadCancellationToken.Register(() =>
        {
            cancellationStarted.TrySetResult(true);
            releaseCancellation.Wait(Timeout);
        });

        Task revocation = harness.PollAsync(() =>
        {
            harness.Revoke(1);

            return null;
        });

        try
        {
            await cancellationStarted.Task.WaitAsync(Timeout);
            gate.Release.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => channel.Incarnation!.Dead.IsCompleted);
        }
        finally
        {
            releaseCancellation.Set();
        }

        await revocation.WaitAsync(Timeout);

        harness.Handled.ShouldHaveSingleItem().TopicPartition.ShouldBe(LifecycleHarness.ToTopicPartition(0));
        harness.Errors.ShouldBeEmpty();

        // The slot was released
        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
    }

    [Fact]
    public async Task OnPartitionsRevoked_ShouldReleaseConsumeLoop_WhenWaitingForRoom()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { BackpressureLimit = 1 });
        Gate gate = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        await harness.DeliverAsync((0, 1));
        await harness.PollAsync(() => CreatePolledResult(0, 2));
        Task nextPoll = harness.PollAsync(() => null);

        // Revoked by the thread closing the client
        Task revocation = Task.Run(() => harness.Revoke(0));
        await nextPoll;
        await LifecycleHarness.WaitUntilAsync(() => IsRevocationWaiting(channel));
        revocation.IsCompleted.ShouldBeFalse();

        gate.Release.TrySetResult(true);
        await revocation.WaitAsync(Timeout);

        // Neither the buffered record nor the polled one are processed
        harness.Handled.ShouldHaveSingleItem();
        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task StartAsync_ShouldEndChannelsAndCancelSubscribers_WhenStartFails(bool isStopRequested)
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> disconnected = NewSignal();
        harness.Client.DisconnectAsync().Returns(_ =>
        {
            disconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });
        harness.OnMessage = async (offset, cancellationToken) =>
        {
            if (!processing.Task.IsCompleted)
            {
                if (isStopRequested)
                    ChannelIncarnation.Current.ShouldNotBeNull().RequestStop();

                processing.TrySetResult(true);
                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            }

            await harness.Consumer.CommitAsync(offset);
            harness.HandlerCommits.Enqueue(offset);
        };

        // The start fails when the consume loop is already running and a message is being processed
        harness.OnLog = log =>
        {
            if (!log.StartsWith("ConsumeLoopHandler started", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            processing.Task.Wait(Timeout).ShouldBeTrue();

            throw new InvalidOperationException("The logger failed.");
        };
        Task assignment = harness.PollAsync(() =>
        {
            harness.AssignOffsets([ToOffset(0, 0)]);

            return null;
        });
        Task delivery = harness.PollAsync(() => CreatePolledResult(0, 0));

        await Should.ThrowAsync<InvalidOperationException>(harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout));
        await Task.WhenAll(assignment, delivery);

        if (isStopRequested)
            await disconnected.Task.WaitAsync(Timeout);

        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Channels.GetRegisteredChannels().Count == 0 && harness.HasLog(ConsumeLoopStoppedLog));
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        harness.HandlerCommits.ShouldBeEmpty();

        // The next start and the next stop work
        await harness.StartAgainAsync();
        harness.Seeks.ShouldBe([ToOffset(0, 0)]);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        _ = harness.Client.Received(isStopRequested ? 1 : 0).DisconnectAsync();
        _ = harness.Client.DidNotReceive().ReconnectAsync();
    }

    private static TopicPartitionOffset ToOffset(int partition, long offset) => new("topic", partition, offset);

    private static ConsumeResult<byte[]?, byte[]?> CreatePolledResult(int partition, long offset, bool isEndOfPartition = false) =>
        new()
        {
            IsPartitionEOF = isEndOfPartition,
            TopicPartitionOffset = ToOffset(partition, offset),
            Message = isEndOfPartition ? null : new Message<byte[]?, byte[]?> { Value = [1], Headers = [] }
        };

    // The revocation interrupts the delays right before waiting for the processing
    private static bool IsRevocationWaiting(PartitionChannel channel) =>
        channel.Incarnation.ShouldNotBeNull().DelaysCancellationToken.IsCancellationRequested;

    private static Func<int> CountEndOfPartitionCallbacks(LifecycleHarness harness)
    {
        int count = 0;
        harness.CallbacksInvoker
            .When(invoker => invoker.Invoke(Arg.Any<Action<IKafkaPartitionEofCallback>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>()))
            .Do(_ => Interlocked.Increment(ref count));

        return () => count;
    }

    // Holds the processing of the record, when it's delivered for the first time, even if it's canceled. It isn't committed then, while the
    // other records are.
    private static Gate HoldFirstDelivery(LifecycleHarness harness, int partition, long offset)
    {
        Gate gate = new();
        TopicPartitionOffset heldOffset = ToOffset(partition, offset);
        int deliveries = 0;

        harness.OnMessage = async (handledOffset, _) =>
        {
            if (handledOffset.AsTopicPartitionOffset() == heldOffset && Interlocked.Increment(ref deliveries) == 1)
            {
                gate.Started.TrySetResult(true);
                await gate.Release.Task.WaitAsync(Timeout, CancellationToken.None);

                return;
            }

            await harness.Consumer.CommitAsync(handledOffset);
            harness.HandlerCommits.Enqueue(handledOffset);
        };

        return gate;
    }

    // Holds the next stop once the consumer is flagged as stopping, before its channels are ended
    private static Gate HoldStop(LifecycleHarness harness)
    {
        Gate gate = new();

        harness.OnLog = log =>
        {
            if (!log.StartsWith("Stopping consumer...", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            gate.Started.TrySetResult(true);
            gate.Release.Task.Wait(Timeout).ShouldBeTrue();
        };

        return gate;
    }

    // Rolls back the second record, whose commit failed after its offset was stored to the client side offset store, and holds the restart of
    // the channel while it loads the stored offsets
    private static async Task<Gate> RestartLoadingStoredOffsetsAsync(LifecycleHarness harness, bool isLoadFailing)
    {
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);
        KafkaOffset[] handled = [.. harness.Handled];
        await harness.Consumer.CommitAsync(handled[0]);

        harness.SetStoredOffsets(new KafkaOffset("topic", 0, 1));
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(handled[1]).AsTask());
        harness.BeforeStore = null;

        Gate loading = new();
        harness.BeforeGetStore = () =>
        {
            harness.BeforeGetStore = null;
            loading.Started.TrySetResult(true);
            loading.Release.Task.Wait(Timeout).ShouldBeTrue();

            if (isLoadFailing)
                throw new InvalidOperationException("The offset store is unavailable.");
        };

        await harness.Consumer.RollbackAsync(handled[1]);
        await loading.Started.Task.WaitAsync(Timeout);

        return loading;
    }

    private sealed class Gate
    {
        public TaskCompletionSource<bool> Started { get; } = NewSignal();

        public TaskCompletionSource<bool> Release { get; } = NewSignal();
    }
}
