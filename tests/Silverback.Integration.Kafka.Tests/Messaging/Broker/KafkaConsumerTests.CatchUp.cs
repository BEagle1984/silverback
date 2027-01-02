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
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Fact]
    public async Task OnRecordReadAsync_ShouldCatchUp_WhenLastRecordBeforeEndIsNeverCommitted()
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect);
        await harness.StartAsync(0);

        harness.SkipCommit(0, 1);
        TaskCompletionSource<bool> gate = harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);

        harness.CountPauses(PipelineHarness.Partition0).ShouldBe(1);

        // The record read last is resolved without being committed (e.g. filtered out)
        gate.TrySetResult(true);
        await harness.WaitUntilCaughtUpAsync();
        await harness.Disconnected.Task.WaitAsync(Timeout);

        harness.Handled.ShouldBe([(0, 0L), (0, 1L)]);
        harness.StoredOffset(0).ShouldBe(1);
        harness.CountPauses(PipelineHarness.Partition0).ShouldBe(1);
        harness.Errors.ShouldBeEmpty();
    }

    // The assignment lock is held while waiting for the client, which can itself be waiting for a callback (e.g. to log) to return
    [Theory]
    [InlineData("wait")]
    [InlineData("read")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task CaughtUpConsumer_ShouldNotWaitForClient_WhenPartitionIsBeingSought(string call)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);
        bool isCompleted = false;
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ =>
            isCompleted = Task.Run(() => call == "wait"
                    ? harness.Consumer.WaitUntilCaughtUpAsync()
                    : harness.Consumer.OnRecordReadAsync(channel, channel.TopicPartition, 1).AsTask())
                .Wait(Timeout));

        harness.Seek(ToOffset(0, 0));

        isCompleted.ShouldBeTrue();
        harness.Errors.ShouldBeEmpty();
    }

    // The client can wait for a log callback, which can wait for the disconnection to begin
    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task CaughtUpConsumer_ShouldDisconnect_WhenPartitionIsBeingSought()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TaskCompletionSource<bool> isCallbackInvoked = NewSignal();
        TaskCompletionSource<bool> callbackCompletion = NewSignal();
        TaskCompletionSource<bool> isDisconnecting = NewSignal();
        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(new KafkaConsumerCaughtUpCallbackContext(harness.Consumer)).Returns(_ =>
        {
            isCallbackInvoked.TrySetResult(true);

            return callbackCompletion.Task;
        });
        harness.Client.When(async client => await client.DisconnectAsync()).Do(_ => isDisconnecting.TrySetResult(true));
        await harness.StartAsync(0);
        await harness.DeliverEndOfPartitionAsync(0, 0);
        await isCallbackInvoked.Task.WaitAsync(Timeout);
        bool isDisconnectedDuringSeek = false;
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ =>
        {
            callbackCompletion.TrySetResult(true);
            isDisconnectedDuringSeek = isDisconnecting.Task.Wait(Timeout);
        });

        harness.Seek(ToOffset(0, 0));

        isDisconnectedDuringSeek.ShouldBeTrue();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnRecordReadAsync_ShouldNotCatchUp_WhenStopIsRequestedWhileLastRecordIsRead()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> releaseProcessing = NewSignal();
        harness.OnMessage = async (_, _) =>
        {
            // Not canceled by the request, for the record to be read completely
            processing.TrySetResult(true);
            await releaseProcessing.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Task.WaitAsync(Timeout);

        try
        {
            // The state of an accepted stop request that isn't carried out yet: the messages that aren't committed are consumed again
            // when the client is connected again
            PartitionChannel channel = harness.GetChannel(0);
            harness.Consumer.CancelProcessingTokenForTest();
            releaseProcessing.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => channel.Incarnation!.Dead.IsCompleted);

            harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        }
        finally
        {
            releaseProcessing.TrySetResult(true);
        }
    }

    [Fact]
    public async Task OnRecordReadAsync_ShouldCatchUp_WhenEndOfPartitionIsReadAfterLastRecordThatIsNeverCommitted()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming, independent: false);
        await harness.StartAsync(0, 1);

        harness.SkipCommit(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1), (1, 0));

        // The partitions share the reader: the last record of partition 0 is read before its end is polled
        await PollHarness.WaitUntilAsync(() => harness.Handled.Contains((1, 0L)));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.DeliverEndOfPartitionAsync(1, 1);

        await harness.WaitUntilCaughtUpAsync();

        harness.StoredOffset(0).ShouldBe(1);
        harness.StoredOffset(1).ShouldBe(1);
        harness.Pauses.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnRecordReadAsync_ShouldCompletePendingBatch_WhenLastRecordBeforeEndIsRead()
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect, PipelineHarnessSubscriber.Batch);
        await harness.StartAsync(0);

        TaskCompletionSource<bool> gate = harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);

        harness.CompletedSequenceSizes.ShouldBeEmpty();

        // The batch of 10 is completed by the end of the partition
        gate.TrySetResult(true);
        await harness.WaitUntilCaughtUpAsync();
        await harness.Disconnected.Task.WaitAsync(Timeout);

        harness.CompletedSequenceSizes.ShouldBe([2]);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 2);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnRecordReadAsync_ShouldNotCatchUpBeforeBatchIsAborted_WhenPendingBatchFailedAtEndOfPartition()
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect, PipelineHarnessSubscriber.FailingBatch);
        await harness.StartAsync(0);

        TaskCompletionSource<bool> gate = harness.Block(0, 0);
        harness.HoldUntilStreamsAborted(0, 0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);

        // One of its subscribers failed, so the batch can't be completed early: it's pending until the other subscriber returns,
        // since only then it's aborted
        gate.TrySetResult(true);
        await harness.WaitUntilEndOfPartitionIsReadAsync(0, 1);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        harness.StoredOffset(0).ShouldBe(0);

        // The aborted batch is skipped by the error policy, which commits it
        harness.SecondSubscriberRelease.TrySetResult(true);
        await harness.WaitUntilCaughtUpAsync();
        await harness.Disconnected.Task.WaitAsync(Timeout);

        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 1);
        harness.IsHoldingStreamAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task OnRecordReadAsync_ShouldCatchUp_WhenStreamIsPendingAtEndOfPartition()
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect, PipelineHarnessSubscriber.Stream);
        await harness.StartAsync(0);

        harness.SkipCommit(0, 1);
        TaskCompletionSource<bool> gate = harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);

        // The pending stream doesn't complete at the end of the partition: the partition is caught up once its records are read,
        // even though the last one isn't committed
        gate.TrySetResult(true);
        await harness.WaitUntilCaughtUpAsync();
        await harness.Disconnected.Task.WaitAsync(Timeout);

        harness.Subscribed.ShouldBe([(0, 0L)]);
        harness.CompletedSequenceSizes.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task OnRecordReadAsync_ShouldNotCatchUpBeforeReplay_WhenPartitionIsSoughtToBeginningWhileLastRecordIsRead()
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect);
        await harness.StartAsync(0);

        harness.SkipCommit(0, 1);
        TaskCompletionSource<bool> gate = harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);

        // The commit of the first record would move the position again
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 1);

        // Nothing is committed anymore until the records are polled again
        await Task.Run(() => harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, Offset.Beginning))).WaitAsync(Timeout);
        await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log => log.Message.StartsWith(
            "Exited processing loop of channel topic[0]",
            StringComparison.Ordinal)));
        gate.TrySetResult(true);

        // The poll that was running during the restart returns no record
        await harness.PollAsync(() => null);

        harness.Handled.ShouldBe([(0, 0L)]);
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.WaitUntilCaughtUpAsync();
        await harness.Disconnected.Task.WaitAsync(Timeout);

        harness.Seeks.ShouldBe([new TopicPartitionOffset(PipelineHarness.Partition0, Offset.Beginning)]);
        harness.Handled.ShouldBe([(0, 0L), (0, 0L), (0, 1L)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("restart")]
    [InlineData("rollback")]
    public async Task OnRecordReadAsync_ShouldNotCatchUpBeforeReplay_WhenReadingIsInterruptedWhileProcessingLastRecord(string interruption)
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect);
        await harness.StartAsync(0);

        TaskCompletionSource<bool> gate = harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await PollHarness.WaitUntilAsync(() => harness.Headers.Count == 2);

        if (interruption == "rollback")
        {
            // Its processing isn't canceled
            await harness.Consumer.RollbackAsync(new KafkaOffset(PipelineHarness.Partition0, 1)).AsTask().WaitAsync(Timeout);
            gate.TrySetResult(true);
        }
        else
        {
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

            // The channel is replaced once its reader, which might still be running, exits
            if (interruption == "restart")
                await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        if (interruption == "stop")
        {
            // Restarted once the reader stopped by the interruption exited
            await PollHarness.WaitUntilAsync(() => harness.Logs.Any(log =>
                log.Message.StartsWith("Exited processing loop of channel topic[0]", StringComparison.Ordinal)));
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        // The partition paused at its end is resumed (by the restart or by the rollback), since it isn't caught up: the record is consumed
        // again
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));
        await harness.PollAsync(() => null);

        harness.Seeks.ShouldBe([new TopicPartitionOffset(PipelineHarness.Partition0, 1)]);
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverAsync((0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.WaitUntilCaughtUpAsync();
        await harness.Disconnected.Task.WaitAsync(Timeout);

        // Paused again at its end, once the record is consumed again
        harness.Pauses.Last().ShouldBe(PipelineHarness.Partition0);
        harness.CountPauses(PipelineHarness.Partition0).ShouldBe(2);
        harness.Subscribed.ShouldBe(interruption == "rollback" ? [(0, 0L), (0, 1L), (0, 1L)] : [(0, 0L), (0, 1L)]);

        // The consumer catches up as soon as the record is processed, even if its offset is still being stored
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 2);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(CatchUpMode.KeepConsuming)]
    [InlineData(CatchUpMode.Disconnect)]
    public async Task EndOfPartition_ShouldCatchUp_WhenChunksOfIncompleteMessageAreLeft(CatchUpMode mode)
    {
        await using PipelineHarness harness = new(mode);
        await harness.StartAsync(0);
        TaskCompletionSource<bool> gate = harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 2, 0, 3));
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 3, 1, 3));
        await harness.DeliverEndOfPartitionAsync(0, 4);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        gate.TrySetResult(true);
        await harness.WaitUntilCaughtUpAsync();

        if (mode == CatchUpMode.Disconnect)
            await harness.Disconnected.Task.WaitAsync(Timeout);

        harness.Subscribed.ShouldBe([(0, 0L), (0, 1L)]);
        harness.StoredOffset(0).ShouldBe(2);
        harness.Errors.ShouldBeEmpty();
    }

    // The message isn't incomplete anymore, even if its last chunk is still being added to it
    [Fact]
    public async Task EndOfPartition_ShouldNotCatchUp_WhenPolledWhileLastChunkIsAdded()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming);
        TaskCompletionSource<bool> added = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnLog = message =>
        {
            if (message.Contains("total length", StringComparison.OrdinalIgnoreCase) && added.TrySetResult(true))
                release.Task.Wait(Timeout).ShouldBeTrue();
        };
        await harness.StartAsync(0);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 0, 0, 2));
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 1, 1, 2));

        try
        {
            await added.Task.WaitAsync(Timeout);
            await harness.DeliverEndOfPartitionAsync(0, 2);

            harness.Subscribed.ShouldBeEmpty();
            harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult(true);
        }

        await harness.WaitUntilCaughtUpAsync();

        harness.Subscribed.Count.ShouldBe(1);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 2);
    }

    // Partition 0 is replayed up to its end while partition 1 is still catching up
    [Theory]
    [InlineData("seek back")]
    [InlineData("seek to end")]
    [InlineData("restart")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldPausePartitionAgain_WhenItIsReadUpToItsEndAgain(string interruption)
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect);
        await harness.StartAsync(0, 1);
        TaskCompletionSource<bool> gate = harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 1 && harness.Headers.Count == 2);

        switch (interruption)
        {
            case "seek back":
                await Task.Run(() => harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, 0))).WaitAsync(Timeout);
                gate.TrySetResult(true);
                await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));
                await harness.PollAsync(() => null);
                harness.IsPartitionCaughtUp(0).ShouldBeFalse();
                await harness.DeliverAsync((0, 0), (0, 1));
                break;
            case "seek to end":
                await Task.Run(() => harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, Offset.End))).WaitAsync(Timeout);
                gate.TrySetResult(true);
                break;
            case "restart":
                await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
                harness.IsPartitionCaughtUp(0).ShouldBeFalse();
                await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
                await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));
                await harness.PollAsync(() => null);
                await harness.DeliverAsync((0, 1));
                break;
        }

        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        await harness.DeliverEndOfPartitionAsync(0, 2);

        int resumesCount = harness.Resumes.Count(partition => partition == PipelineHarness.Partition0);
        harness.CountPauses(PipelineHarness.Partition0).ShouldBe(resumesCount + 1);
        harness.Disconnected.Task.IsCompleted.ShouldBeFalse();
    }

    // The end of the partition can follow the dropped record in the same poll
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming)]
    [InlineData(CatchUpMode.Disconnect)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldNotCatchUp_WhenSoughtRecordIsDroppedWhileStopping(CatchUpMode mode)
    {
        await using PipelineHarness harness = new(mode);
        await harness.StartAsync(0);
        harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await PollHarness.WaitUntilAsync(() => harness.Headers.Count == 2);

        // The partition is sought back to its last record during the poll, which returns the record once the consumer is stopping
        Gate poll = new();
        Task pendingPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return PipelineHarness.Record(0, 1);
        });
        await poll.Started.Task.WaitAsync(Timeout);
        harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, 1));
        await PollHarness.WaitUntilAsync(() => harness.Logs.Count(log => log.Message.StartsWith(
            "Starting processing loop of channel topic[0]",
            StringComparison.Ordinal)) == 2);

        harness.OnLog = log =>
        {
            if (!log.StartsWith("Stopping consumer...", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            poll.Release.TrySetResult(true);
            pendingPoll.Wait(Timeout).ShouldBeTrue();
            harness.DeliverEndOfPartitionAsync(0, 2).Wait(Timeout).ShouldBeTrue();
        };
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.DeliverAsync((0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.WaitUntilCaughtUpAsync();

        harness.Subscribed.ShouldBe([(0, 0L), (0, 1L)]);
        harness.Errors.ShouldBeEmpty();
    }

    // Partition 1 ends with an incomplete message, which doesn't prevent the consumer from being caught up. It's left to the next connection, if
    // the partition is paused at its end, or consumed again
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming)]
    [InlineData(CatchUpMode.Disconnect)]
    public async Task Rollback_ShouldCatchUpPartitionWithWaitingRecords_WhenMessageOfOtherPartitionIsRolledBack(CatchUpMode mode)
    {
        await using PipelineHarness harness = new(mode, independent: false);
        TopicPartition partition1 = new("topic", 1);
        await harness.StartAsync(0, 1);
        await harness.PollAsync(() => PipelineHarness.Chunk(1, 0, 0, 2));
        await harness.DeliverEndOfPartitionAsync(1, 1);
        TaskCompletionSource<bool> processing = harness.Block(0, 0);
        await harness.DeliverAsync((0, 0));
        await PollHarness.WaitUntilAsync(() => harness.Headers.Count == 2);
        harness.IsPartitionCaughtUp(1).ShouldBeFalse();

        await harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0));
        processing.TrySetResult(true);
        await PollHarness.WaitUntilAsync(() => harness.Logs.Count(log => log.Message.StartsWith(
            "Starting processing loop of channel",
            StringComparison.Ordinal)) == 2);

        harness.IsPartitionCaughtUp(1).ShouldBeTrue();
        harness.Resumes.Contains(partition1).ShouldBe(mode == CatchUpMode.KeepConsuming);

        // The poll that was running during the restart returns no record
        await harness.PollAsync(() => null);

        if (mode == CatchUpMode.KeepConsuming)
        {
            await harness.PollAsync(() => PipelineHarness.Chunk(1, 0, 0, 2));
            await harness.DeliverEndOfPartitionAsync(1, 1);
        }

        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.WaitUntilCaughtUpAsync();
        harness.StoredOffset(1).ShouldBe(0);
        harness.Errors.ShouldBeEmpty();
    }

    // Partition 0 ends with a message that waits for other ones, which is left to the next connection. The one of partition 1 isn't processed
    // before the consumer is stopped.
    [Theory]
    [InlineData("none", true)]
    [InlineData("paused by user", true)]
    [InlineData("resumed by user", false)]
    [InlineData("end not reported again", true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task StopAsync_ShouldCatchUpAndPausePartitionWithWaitingRecords_WhenItWasReadUpToItsEnd(string state, bool expectedPaused)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition0 = LifecycleHarness.ToTopicPartition(0);
        Gate processing = new();
        harness.IsDropped = offset =>
        {
            if (offset.TopicPartition.Partition != 0)
                return false;

            ConsumerPipelineContext context = harness.GetContext(0, 0);
            context.JoinTransaction(offset);
            context.ExpectInput();

            return true;
        };
        harness.OnMessage = async (offset, cancellationToken) =>
        {
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, cancellationToken);
            await harness.Consumer.CommitAsync(offset);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.WaitUntilEndOfPartitionIsReadAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        switch (state)
        {
            case "paused by user":
                harness.Consumer.Pause([partition0]);
                break;
            case "resumed by user":
                harness.Consumer.Resume([partition0]);
                break;
            case "end not reported again":
                harness.Seek(new TopicPartitionOffset(partition0, 0));
                await harness.WaitUntilRestartedAsync();
                await harness.DeliverAsync((0, 0));
                await LifecycleHarness.WaitUntilAsync(() => harness.GetChannel(0).PartitionsReadToEnd.Contains(partition0));
                harness.Paused.ShouldBeEmpty();
                break;
        }

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        harness.Paused.Contains(partition0).ShouldBe(expectedPaused);

        processing.Release.TrySetResult(true);
        await harness.DeliverAsync((1, 0));
        await harness.DeliverEndOfPartitionAsync(1, 1);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Stored.ShouldNotContain(offset => offset.Partition == 0 && offset.Offset > 0);
        harness.Errors.ShouldBeEmpty();
    }

    // Partition 0 ends with a message that waits for other ones, and its channel is dead when the last message of partition 1 completes. A
    // later message is followed by another end, which isn't read before the consumer is stopped.
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming, false)]
    [InlineData(CatchUpMode.KeepConsuming, true)]
    [InlineData(CatchUpMode.Disconnect, false)]
    [InlineData(CatchUpMode.Disconnect, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task StopAsync_ShouldNotPreventCatchUp_WhenPartitionWithWaitingRecordsIsStoppedBeforeOtherOne(
        CatchUpMode mode,
        bool hasLaterMessage)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = mode });
        Gate processing = new();
        Gate laterProcessing = new();
        harness.IsDropped = offset =>
        {
            if (offset.TopicPartition.Partition != 0 || offset.Offset != 0)
                return false;

            ConsumerPipelineContext context = harness.GetContext(0, 0);
            context.JoinTransaction(offset);
            context.ExpectInput();

            return true;
        };
        harness.OnMessage = async (offset, _) =>
        {
            if (offset.TopicPartition.Partition == 0)
            {
                laterProcessing.Started.TrySetResult(true);
                await laterProcessing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
                return;
            }

            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
            await harness.Consumer.CommitAsync(offset);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await LifecycleHarness.WaitUntilAsync(() => harness.Contexts.Any(context => context.DeliveryTransaction.IsWaitingForInput));
        await harness.DeliverAsync((1, 0));
        await harness.DeliverEndOfPartitionAsync(1, 1);
        await processing.Started.Task.WaitAsync(Timeout);

        if (hasLaterMessage)
        {
            harness.Consumer.Resume([LifecycleHarness.ToTopicPartition(0)]);
            await harness.DeliverAsync((0, 1));
            await harness.DeliverEndOfPartitionAsync(0, 2);
            await laterProcessing.Started.Task.WaitAsync(Timeout);
        }

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        PartitionChannel channel = harness.GetChannel(0);

        Task stopTask = harness.Consumer.StopAsync().AsTask();
        await LifecycleHarness.WaitUntilAsync(() => channel.IsEnding);
        laterProcessing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 1);
        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();

        processing.Release.TrySetResult(true);
        await stopTask.WaitAsync(Timeout);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    // The record of partition 1 might be the one that partition 0 is waiting for: with a custom sequence, both have to be consumed again
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task StopAsync_ShouldNotCatchUpPartitionWithWaitingRecords_WhenItsEndWasNotReadYet()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.Disconnect,
            ProcessPartitionsIndependently = false
        });
        TopicPartition partition0 = LifecycleHarness.ToTopicPartition(0);
        Gate processing = new();
        harness.IsDropped = offset =>
        {
            if (offset.TopicPartition.Partition != 0)
                return false;

            ConsumerPipelineContext context = harness.GetContext(0, 0);
            context.JoinTransaction(offset);
            context.ExpectInput();

            return true;
        };
        harness.OnMessage = async (_, cancellationToken) =>
        {
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, cancellationToken);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.PollAsync(() => null);
        harness.Paused.ShouldBe([partition0]);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.StartAgainAsync();
        await harness.PollAsync(() => null);

        harness.Resumes.ShouldContain(partition0);
    }

    // The channel begins to end before the end of partition 0 is evaluated: partition 1 might have the records that it's waiting for
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldNotCatchUpPartitionWithWaitingRecords_WhenChannelIsEnding(bool isCallbackRunning)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.Disconnect,
            ProcessPartitionsIndependently = false
        });
        Gate callback = new();
        Gate processing = new();
        harness.CallbacksInvoker
            .When(async invoker => await invoker.InvokeAsync(
                Arg.Any<Func<IKafkaPartitionEofCallback, Task>>(),
                Arg.Any<IServiceProvider?>(),
                Arg.Any<bool>()))
            .Do(_ =>
            {
                callback.Started.TrySetResult(true);
                callback.Release.Task.Wait(Timeout).ShouldBeTrue();
            });
        harness.IsDropped = offset =>
        {
            if (offset.TopicPartition.Partition != 0)
                return false;

            ConsumerPipelineContext context = harness.GetContext(0, 0);
            context.JoinTransaction(offset);
            context.ExpectInput();

            return true;
        };
        harness.OnMessage = async (_, _) =>
        {
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));

        // Handled before the end is polled, or it would be read up to it
        await LifecycleHarness.WaitUntilAsync(() => harness.Logs.Count(log => log.StartsWith("Reading channel", StringComparison.Ordinal)) == 2);

        if (isCallbackRunning)
        {
            await harness.DeliverEndOfPartitionAsync(0, 1);
            await callback.Started.Task.WaitAsync(Timeout);
        }
        else
        {
            await harness.DeliverAsync((1, 0));
            await processing.Started.Task.WaitAsync(Timeout);
        }

        harness.Seek(new TopicPartitionOffset(LifecycleHarness.ToTopicPartition(1), 0));

        if (!isCallbackRunning)
            await harness.DeliverEndOfPartitionAsync(0, 1);

        callback.Release.TrySetResult(true);
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        harness.Paused.ShouldBeEmpty();
        harness.Seeks.ShouldContain(new TopicPartitionOffset(LifecycleHarness.ToTopicPartition(0), 0));
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task EndOfPartition_ShouldWaitForAsynchronousCallbackBeforeNextRecord()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { EnablePartitionEof = true });
        Gate callback = new();
        Gate processing = new();
        harness.CallbacksInvoker.InvokeAsync(
                Arg.Any<Func<IKafkaPartitionEofCallback, Task>>(),
                Arg.Any<IServiceProvider?>(),
                Arg.Any<bool>())
            .Returns(_ =>
            {
                callback.Started.TrySetResult(true);
                return new ValueTask(callback.Release.Task);
            });
        harness.OnMessage = (_, _) =>
        {
            processing.Started.TrySetResult(true);
            return Task.CompletedTask;
        };
        await harness.StartAsync(0);

        await harness.DeliverEndOfPartitionAsync(0, 0);
        await callback.Started.Task.WaitAsync(Timeout);
        await harness.DeliverAsync((0, 0));

        await Should.ThrowAsync<TimeoutException>(() => processing.Started.Task.WaitAsync(TimeSpan.FromMilliseconds(100)));

        callback.Release.TrySetResult(true);
        await processing.Started.Task.WaitAsync(Timeout);
    }

    // The end was polled, but not read yet, when the last record before it is handled. The user's pause doesn't let it be read again.
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task StopAsync_ShouldCatchUpPartitionWithWaitingRecords_WhenLastOneIsHandledAfterEndWasPolled()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition0 = LifecycleHarness.ToTopicPartition(0);
        Gate callback = new();
        Gate handling = new();
        harness.CallbacksInvoker
            .When(async invoker => await invoker.InvokeAsync(
                Arg.Any<Func<IKafkaPartitionEofCallback, Task>>(),
                Arg.Any<IServiceProvider?>(),
                Arg.Any<bool>()))
            .Do(_ =>
            {
                callback.Started.TrySetResult(true);
                callback.Release.Task.Wait(Timeout).ShouldBeTrue();
            });
        harness.IsDropped = offset =>
        {
            handling.Started.TrySetResult(true);
            handling.Release.Task.Wait(Timeout).ShouldBeTrue();
            ConsumerPipelineContext context = harness.GetContext(0, 0);
            context.JoinTransaction(offset);
            context.ExpectInput();

            return true;
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await handling.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        harness.Consumer.Pause([partition0]);
        handling.Release.TrySetResult(true);
        await callback.Started.Task.WaitAsync(Timeout);

        Task stopTask = harness.Consumer.StopAsync().AsTask();
        await LifecycleHarness.WaitUntilAsync(() => harness.GetChannel(0).IsEnding);
        callback.Release.TrySetResult(true);
        await stopTask.WaitAsync(Timeout);

        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        await harness.StartAgainAsync();
        harness.Paused.ShouldContain(partition0);
        await harness.DeliverEndOfPartitionAsync(1, 0);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    // The first record of a sequence was filtered out: it's rolled back with the ones that are waiting, although it's resolved already. The
    // user's pause doesn't let it be read again. If the waiting record is from the other partition, the last one before the end of the first
    // partition is processed while the consumer is stopping.
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming, 0)]
    [InlineData(CatchUpMode.KeepConsuming, 1)]
    [InlineData(CatchUpMode.Disconnect, 0)]
    [InlineData(CatchUpMode.Disconnect, 1)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task StopAsync_ShouldCatchUp_WhenResolvedRecordIsRolledBackWithWaitingOne(CatchUpMode mode, int waitingPartition)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = mode,
            ProcessPartitionsIndependently = false
        });
        KafkaOffset filteredOffset = new("topic", 0, 0);
        KafkaOffset waitingOffset = new("topic", waitingPartition, waitingPartition == 0 ? 1 : 0);
        harness.IsDropped = offset =>
        {
            if (offset.Equals(filteredOffset))
            {
                harness.Consumer.CommitAsync(offset).AsTask().Wait(Timeout).ShouldBeTrue();
                return true;
            }

            bool isWaiting = offset.Equals(waitingOffset);
            ConsumerPipelineContext context = harness.GetContext(offset.TopicPartition.Partition, offset.Offset);
            context.JoinTransaction(offset);

            if (isWaiting)
                context.ExpectInput();

            context.Incarnation.RunAsync(async () =>
            {
                await LifecycleHarness.WaitUntilAsync(() => context.Incarnation.IsEnding);
                context.ReportOutcome(isWaiting ? DeliveryOutcome.RolledBack : DeliveryOutcome.Committed);

                if (isWaiting)
                    await harness.Consumer.RollbackAsync([filteredOffset, waitingOffset]);
            }).FireAndForget();

            return true;
        };
        await harness.StartAsync(0, 1, 2);
        await harness.DeliverAsync((0, 0), (0, 1));

        if (waitingPartition == 1)
            await harness.DeliverAsync((1, 0));

        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.DeliverEndOfPartitionAsync(1, waitingPartition);
        await harness.WaitUntilEndOfPartitionIsReadAsync(1, waitingPartition);
        harness.Consumer.Pause([LifecycleHarness.ToTopicPartition(0), LifecycleHarness.ToTopicPartition(1)]);
        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();
        await harness.DeliverEndOfPartitionAsync(2, 0);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    // Only once the channel is dead, it's known that the message before the waiting one was processed
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming)]
    [InlineData(CatchUpMode.Disconnect)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task StopAsync_ShouldCatchUp_WhenMessageBeforeWaitingRecordIsProcessedWhileStopping(CatchUpMode mode)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = mode });
        TaskCompletionSource<bool> processing = NewSignal();
        harness.IsDropped = offset =>
        {
            ConsumerPipelineContext context = harness.GetContext(0, offset.Offset);
            context.JoinTransaction(offset);

            if (offset.Offset == 0)
            {
                context.Incarnation.RunAsync(async () =>
                {
                    await processing.Task.WaitAsync(Timeout);
                    context.ReportOutcome(DeliveryOutcome.Committed);
                }).FireAndForget();
            }
            else
            {
                context.ExpectInput();
                context.Incarnation.RunAsync(async () =>
                {
                    await LifecycleHarness.WaitUntilAsync(() => context.Incarnation.IsEnding);
                    context.ReportOutcome(DeliveryOutcome.RolledBack);
                    await harness.Consumer.RollbackAsync(offset);
                }).FireAndForget();
            }

            return true;
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.WaitUntilEndOfPartitionIsReadAsync(0, 2);
        PartitionChannel channel = harness.GetChannel(0);

        Task stopTask = harness.Consumer.StopAsync().AsTask();
        await LifecycleHarness.WaitUntilAsync(() => channel.IsEnding);
        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();

        processing.TrySetResult(true);
        await stopTask.WaitAsync(Timeout);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task Seek_ShouldCatchUpPartitionWithWaitingRecords_WhenOffsetDoesNotPrecedeItsEnd(long offset, bool isCaughtUp)
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming);
        await harness.StartAsync(0, 1);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 0, 0, 2));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.WaitUntilEndOfPartitionIsReadAsync(0, 1);
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, offset));
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));

        harness.IsPartitionCaughtUp(0).ShouldBe(isCaughtUp);
    }

    // The message completed after the end of partition 0 includes the chunk that precedes it
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler runs before the harness is disposed")]
    public async Task CommitAsync_ShouldNotCatchUp_WhenMessageCompletedAfterEndOfOtherPartitionIsProcessed()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming);
        Gate processing = new();
        harness.OnSubscribed = async () =>
        {
            harness.OnSubscribed = null;
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout);
        };
        await harness.StartAsync(0, 1);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 0, 0, 2));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.WaitUntilEndOfPartitionIsReadAsync(0, 1);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 1, 1, 2));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.DeliverAsync((1, 0));
        await harness.DeliverEndOfPartitionAsync(1, 1);
        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(1));

        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();

        processing.Release.TrySetResult(true);
        await harness.WaitUntilCaughtUpAsync();
    }

    [Fact]
    public async Task Seek_ShouldKeepPartitionCaughtUp_WhenItWasReadUpToItsEndBeforeMessageWasCompleted()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming);
        await harness.StartAsync(0, 1);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 0, 0, 2));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.WaitUntilEndOfPartitionIsReadAsync(0, 1);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 1, 1, 2));
        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));

        harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, 0));
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(1, 0);

        await harness.WaitUntilCaughtUpAsync();
    }

    // The messages produced after the end delay the next one that the client reports
    [Fact]
    public async Task OnRecordReadAsync_ShouldCompleteBatch_WhenLastRecordBeforeEndIsReadAgain()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming, PipelineHarnessSubscriber.Batch);
        await harness.StartAsync(0, 1);
        harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await PollHarness.WaitUntilAsync(() => harness.Headers.Count == 2);
        harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, 0));
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));
        await harness.PollAsync(() => null);

        await harness.DeliverAsync((0, 0), (0, 1));

        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        harness.CompletedSequenceSizes.ShouldBe([2]);
        harness.Errors.ShouldBeEmpty();
    }

    // Also if the whole consumer is caught up already: the batch would otherwise be left open until the disconnection, which might be waiting
    // for it (e.g. because of a callback)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnRecordReadAsync_ShouldCompleteBatch_WhenCaughtUpPartitionIsReplayedAndPausedAtEnd(bool isConsumerCaughtUp)
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect, PipelineHarnessSubscriber.Batch);
        await harness.StartAsync(isConsumerCaughtUp ? [0] : [0, 1]);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));

        if (isConsumerCaughtUp)
            await harness.WaitUntilCaughtUpAsync();
        else
            harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();

        harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, 0));
        harness.Consumer.Resume([PipelineHarness.Partition0]);
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));
        await harness.PollAsync(() => null);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);

        await PollHarness.WaitUntilAsync(() => harness.CompletedSequenceSizes.Count == 2);
        harness.CompletedSequenceSizes.ShouldBe([2, 2]);
        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        harness.CountPauses(PipelineHarness.Partition0).ShouldBe(2);
    }

    [Fact]
    public async Task OnRecordReadAsync_ShouldNotCompleteBatch_WhenCaughtUpPartitionIsReplayed()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming, PipelineHarnessSubscriber.Batch);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        int headersCount = harness.Headers.Count;
        harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, 0));
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));
        await harness.PollAsync(() => null);

        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await PollHarness.WaitUntilAsync(() => harness.Headers.Count == headersCount + 3);

        harness.CompletedSequenceSizes.ShouldBe([2]);
    }

    // The client doesn't report the end of a paused partition, e.g. to the callbacks
    [Fact]
    public async Task EndOfPartition_ShouldBeReadAgain_WhenPartitionIsPausedAtRecordPastItsEnd()
    {
        await using PipelineHarness harness = new(CatchUpMode.Disconnect);
        await harness.StartAsync(0, 1);
        harness.Block(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await PollHarness.WaitUntilAsync(() => harness.Headers.Count == 2);
        harness.Consumer.Seek(new TopicPartitionOffset(PipelineHarness.Partition0, 0));
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(PipelineHarness.Partition0));
        await harness.PollAsync(() => null);

        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await PollHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
        await harness.PollAsync(() => null);
        await PollHarness.WaitUntilAsync(() => CountEnds() > 0);

        CountEnds().ShouldBe(1);
        harness.CountPauses(PipelineHarness.Partition0).ShouldBe(2);
        harness.Handled.ShouldNotContain((0, 2L));

        int CountEnds() => harness.Logs.Count(log => log.Message.StartsWith("Partition EOF reached: topic[0]@2", StringComparison.Ordinal));
    }

    // The end held for the record that was left would be read before the ones before it are consumed again
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldNotCatchUp_WhenRecordPastEndIsLeftWhileChannelIsRestarting()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        Gate firstAttempt = new();
        Gate secondAttempt = new();
        int attempts = 0;
        harness.OnMessage = async (offset, _) =>
        {
            if (offset.Offset != 0 || ++attempts > 2)
            {
                await harness.Consumer.CommitAsync(offset);
                return;
            }

            if (attempts == 1)
            {
                await firstAttempt.Release.Task.WaitAsync(Timeout, CancellationToken.None);
                await harness.Consumer.RollbackAsync(offset);
                return;
            }

            await harness.Consumer.RollbackAsync(offset);
            secondAttempt.Started.TrySetResult(true);
            await secondAttempt.Release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        firstAttempt.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Seeks.IsEmpty);
        await harness.WaitUntilRestartedAsync();

        await harness.DeliverAsync((0, 0));
        await secondAttempt.Started.Task.WaitAsync(Timeout);
        await harness.DeliverAsync((0, 1), (0, 2));
        secondAttempt.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Seeks.Count == 3);
        await harness.WaitUntilRestartedAsync();
        await harness.PollAsync(() => null);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(0));
    }

    // The end of partition 0 completes the batch of the other one, which would otherwise hold back its messages until its own end, but the
    // later records of partition 0 don't
    [Fact]
    public async Task OnRecordReadAsync_ShouldCompleteBatchOnlyOnce_WhenPartitionIsWaitingForChunks()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming, PipelineHarnessSubscriber.Batch, false);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await PollHarness.WaitUntilAsync(() => harness.Subscribed.Count == 1);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 0, 0, 3));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await PollHarness.WaitUntilAsync(() => harness.CompletedSequenceSizes.Count == 1);

        await harness.DeliverAsync((1, 1));
        await PollHarness.WaitUntilAsync(() => harness.Subscribed.Count == 2);
        await harness.PollAsync(() => PipelineHarness.Chunk(0, 1, 1, 3));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.DeliverAsync((1, 2));
        await PollHarness.WaitUntilAsync(() => harness.Subscribed.Count == 3);

        harness.CompletedSequenceSizes.ShouldBe([1]);

        await harness.DeliverEndOfPartitionAsync(1, 3);
        await harness.WaitUntilCaughtUpAsync();

        harness.CompletedSequenceSizes.ShouldBe([1, 2]);
    }

    // The sequence isn't waiting while the message of partition 1, which is caught up, is being added to it: nothing else checks the partitions
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task OnRecordReadAsync_ShouldCatchUp_WhenRecordOfCaughtUpPartitionJoinsOpenSequence()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = false
        });
        bool? isCaughtUpWhenJoining = null;

        // The transactions of the messages are left without an outcome
        harness.IsDropped = offset =>
        {
            ConsumerPipelineContext context = harness.GetContext(offset.TopicPartition.Partition, offset.Offset);
            context.JoinTransaction(offset);

            switch (offset.TopicPartition.Partition.Value, offset.Offset.Value)
            {
                case (0, 0):
                    context.ExpectInput();
                    break;
                case (1, 0):
                    harness.Consumer.CommitAsync(offset).AsTask().Wait(Timeout).ShouldBeTrue();
                    break;
                case (1, 1):
                    ConsumerPipelineContext sequenceContext = harness.GetContext(0, 0);
                    sequenceContext.JoinTransaction(offset);
                    harness.Consumer.CommitAsync(new KafkaOffset("topic", 2, 0)).AsTask().Wait(Timeout).ShouldBeTrue();
                    isCaughtUpWhenJoining = harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted;
                    sequenceContext.ExpectInput();
                    break;
            }

            return true;
        };
        await harness.StartAsync(0, 1, 2);
        await harness.DeliverAsync((0, 0), (1, 0), (2, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.DeliverEndOfPartitionAsync(1, 1);
        await harness.DeliverEndOfPartitionAsync(2, 1);
        await harness.WaitUntilEndOfPartitionIsReadAsync(2, 1);
        harness.IsPartitionCaughtUp(1).ShouldBeTrue();

        await harness.DeliverAsync((1, 1));
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);

        isCaughtUpWhenJoining.ShouldBe(false);
    }

    // The message of partition 1 belongs to the transaction, but isn't among the ones specified
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback runs before the harness is disposed")]
    public async Task CommitAsync_ShouldCatchUpOtherPartitionOfSharedChannel_WhenItsMessageIsResolvedByTheSameTransaction()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = false
        });

        // The transaction is left without an outcome
        harness.IsDropped = offset =>
        {
            harness.GetContext(0, 0).JoinTransaction(offset);

            return true;
        };
        await harness.StartAsync(0, 1, 2);
        await harness.DeliverAsync((0, 0), (1, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.DeliverEndOfPartitionAsync(1, 1);
        await harness.WaitUntilEndOfPartitionIsReadAsync(1, 1);
        harness.IsPartitionCaughtUp(1).ShouldBeFalse();

        harness.GetContext(0, 0).ReportOutcome(DeliveryOutcome.Committed);
        await harness.Consumer.CommitAsync(new KafkaOffset("topic", 0, 0));

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
        harness.IsPartitionCaughtUp(1).ShouldBeTrue();
        harness.Consumer.WaitUntilCaughtUpAsync().IsCompleted.ShouldBeFalse();
    }

    // Without waiting for the channel to be done, since a callback invoked by the commit can wait for the catch-up
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task CommitAsync_ShouldCatchUp_WhenOtherPartitionOfSharedChannelIsWaitingForChunksAfterSeekToEnd()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = false
        });
        Gate processing = new();
        bool? isCaughtUpWhenCommitted = null;
        harness.IsDropped = offset =>
        {
            if (offset.TopicPartition.Partition != 1)
                return false;

            ConsumerPipelineContext context = harness.GetContext(1, 0);
            context.JoinTransaction(offset);
            context.ExpectInput();

            return true;
        };
        harness.OnMessage = async (offset, _) =>
        {
            processing.Started.TrySetResult(true);
            await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
            harness.GetContext(0, 0).ReportOutcome(DeliveryOutcome.Committed);
            await harness.Consumer.CommitAsync(offset);
            isCaughtUpWhenCommitted = harness.IsPartitionCaughtUp(0);
        };
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0), (0, 0));
        await harness.DeliverEndOfPartitionAsync(1, 1);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(0, Offset.End));
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        processing.Release.TrySetResult(true);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        await harness.WaitUntilRestartedAsync();

        isCaughtUpWhenCommitted.ShouldBe(true);
    }

    // The client doesn't report the end of the partition again, unless the next start seeks it
    [Theory]
    [InlineData(CatchUpMode.KeepConsuming, true, true)]
    [InlineData(CatchUpMode.KeepConsuming, true, false)]
    [InlineData(CatchUpMode.KeepConsuming, false, true)]
    [InlineData(CatchUpMode.KeepConsuming, false, false)]
    [InlineData(CatchUpMode.Disconnect, true, true)]
    [InlineData(CatchUpMode.Disconnect, true, false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task WaitUntilCaughtUpAsync_ShouldComplete_WhenEndOfPartitionIsPolledWhileStopping(
        CatchUpMode mode,
        bool isIndependent,
        bool isCommittedBeforeStop)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = mode,
            ProcessPartitionsIndependently = isIndependent
        });
        TaskCompletionSource<bool> disconnected = NewSignal();
        harness.Client.DisconnectAsync().Returns(_ =>
        {
            disconnected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });
        Gate processing = isCommittedBeforeStop ? new Gate() : HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));

        if (isCommittedBeforeStop)
            await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        else
            await processing.Started.Task.WaitAsync(Timeout);

        Gate poll = new();
        Task pendingPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 1, true);
        });

        try
        {
            await poll.Started.Task.WaitAsync(Timeout);
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        }
        finally
        {
            poll.Release.TrySetResult(true);
            processing.Release.TrySetResult(true);
        }

        await pendingPoll;
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        harness.IsPartitionCaughtUp(0).ShouldBe(isCommittedBeforeStop);

        await harness.StartAgainAsync();

        if (!isCommittedBeforeStop)
        {
            harness.Seeks.ShouldBe([ToOffset(0, 0)]);
            await harness.DeliverAsync((0, 0));
        }

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);

        if (mode == CatchUpMode.Disconnect)
            await disconnected.Task.WaitAsync(Timeout);

        harness.Stored.ShouldBe([ToOffset(0, 1)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The end that was returned already when the partition is sought back is read ahead of the records to be consumed again
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndOfPartition_ShouldNotCompleteCatchUp_WhenPartitionIsSoughtBackAfterChannelWasStartedDuringPoll(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = isIndependent
        });
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await processing.Started.Task.WaitAsync(Timeout);

        Gate poll = new();
        Task pendingPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 2, true);
        });

        try
        {
            await poll.Started.Task.WaitAsync(Timeout);
            await harness.Consumer.RollbackAsync(harness.Handled.Last());
            processing.Release.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);
            harness.Consumer.Seek(ToOffset(0, 0));
            await LifecycleHarness.WaitUntilAsync(() => harness.Resumes.Count == 2);
        }
        finally
        {
            processing.Release.TrySetResult(true);
            poll.Release.TrySetResult(true);
        }

        await pendingPoll;
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverAsync((0, 1));
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);

        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 1), ToOffset(0, 2)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The first end is held until a channel can take it, while the second one is tracked at once
    [Fact]
    public async Task EndOfPartition_ShouldNotCatchUpUntilProcessingIsCompleted_WhenPolledAgainWhileStoppingAfterSeekToEnd()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, Offset.End));
        await harness.DeliverEndOfPartitionAsync(0, 1);

        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 1, true);
        });
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        processing.Release.TrySetResult(true);
        await harness.StartAgainAsync();

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Handled.Count.ShouldBe(1);
    }

    // The seek to the end skips the records that follow the last polled one, but they precede the end
    [Fact]
    public async Task Seek_ShouldNotCatchUp_WhenEndWasPolledWhileStoppingAfterSeekToEndAndOffsetPrecedesIt()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, Offset.End));
        await harness.DeliverEndOfPartitionAsync(0, 5);

        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 5, true);
        });
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        harness.Seek(ToOffset(0, 2));
        processing.Release.TrySetResult(true);
        await harness.StartAgainAsync();

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverAsync((0, 2));
        await harness.DeliverEndOfPartitionAsync(0, 5);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback runs before the harness is disposed")]
    public async Task EndOfPartition_ShouldNotCatchUp_WhenPolledAfterRestartOfSharedChannelFailed()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = false
        });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (1, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Throw(new KafkaException(ErrorCode.Local_State));

        await harness.PollAsync(() =>
        {
            harness.Consumer.RollbackAsync(new KafkaOffset("topic", 0, 0)).AsTask().Wait(Timeout).ShouldBeTrue();
            processing.Release.TrySetResult(true);
            LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0).Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(1, 1, true);
        });
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));

        // Its record is consumed again once reconnected
        harness.IsPartitionCaughtUp(1).ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the consumer is disposed.")]
    public async Task WaitUntilCaughtUpAsync_ShouldThrow_WhenCatchUpIsNotEnabled()
    {
        IConfluentConsumerWrapper client = CreateSubstituteClient();
        using KafkaConsumer consumer = CreateSubstituteConsumer(client);

        Func<Task> act = () => consumer.WaitUntilCaughtUpAsync(TestContext.Current.CancellationToken);

        Exception exception = await act.ShouldThrowAsync<InvalidOperationException>();
        exception.Message.ShouldStartWith("The catch-up isn't enabled for this consumer.");
    }
}
