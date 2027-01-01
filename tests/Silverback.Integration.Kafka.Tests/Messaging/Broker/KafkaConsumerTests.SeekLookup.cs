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
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

// The offsets that the client looks up in the background: pausing, resuming or seeking the partition meanwhile starts the lookup over, and
// skips the messages produced since
public partial class KafkaConsumerTests
{
    private const long End = -1;

    private const long Beginning = -2;

    private const long Unset = -1001;

    private const long ThirdLast = -2003;

    [Theory]
    [InlineData(End)]
    [InlineData(Beginning)]
    [InlineData(Unset)]
    [InlineData(ThirdLast)]
    public async Task Seek_ShouldNeitherPauseNorSeekAgain_WhenOffsetIsLookedUpByClient(long offset)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await processing.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        harness.Seek(ToOffset(0, offset));

        channel.IsEnding.ShouldBeTrue();
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        GetNativeCalls(harness).ShouldBe(["Seek"]);
        harness.Seeks.ShouldBe([ToOffset(0, offset)]);

        await harness.DeliverAsync((0, 20));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 1L, 20L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(End)]
    [InlineData(Beginning)]
    [InlineData(Unset)]
    [InlineData(ThirdLast)]
    public async Task Seek_ShouldStartFromFirstPolledRecord_WhenRecordIsPolledBeforeRestart(long offset)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, offset));
        await harness.PollAsync(() => null);

        await harness.DeliverAsync((0, 20));

        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, offset), ToOffset(0, 20)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 20));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(End, false)]
    [InlineData(End, true)]
    [InlineData(Beginning, false)]
    [InlineData(Beginning, true)]
    [InlineData(ThirdLast, false)]
    [InlineData(ThirdLast, true)]
    public async Task Seek_ShouldDropRecordOfPreviousPosition_WhenOffsetIsLookedUpByClient(long offset, bool isStopped)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);

        await PollWhileSeekingAsync(harness, offset, harness.Positions.ReturnBeforeSeek(CreatePolledResult(0, 5)), isStopped);

        GetNativeCalls(harness).ShouldBe(["Seek"]);

        await harness.DeliverAsync((0, 20));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([20L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(End, false)]
    [InlineData(End, true)]
    [InlineData(Unset, false)]
    [InlineData(ThirdLast, false)]
    public async Task Seek_ShouldStartFromRecordReturnedByRunningPoll_WhenOffsetIsLookedUpByClient(long offset, bool isStopped)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, offset));

            return CreatePolledResult(0, 20);
        });
        await harness.PollAsync(() => null);

        if (isStopped)
        {
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await StartAndPollAsync(harness);
        }

        harness.Handled.Count.ShouldBe(1);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // The lookup isn't started over
        harness.Seeks.ShouldBe([ToOffset(0, offset), ToOffset(0, 20)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 20), (0, 21));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L, 21L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldStartFromFirstRecord_WhenTwoArePolledBeforeRestart()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));

            return CreatePolledResult(0, 20);
        });
        await harness.DeliverAsync((0, 21));

        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, End), ToOffset(0, 20)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 20), (0, 21));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L, 21L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The client reports the end at the next offset, the mocked one at the offset of the last record
    [Theory]
    [InlineData(20)]
    [InlineData(21)]
    public async Task Seek_ShouldStartFromRecord_WhenEndOfPartitionIsPolledAfterItBeforeRestart(long endOffset)
    {
        await using LifecycleHarness harness = new();
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));

            return CreatePolledResult(0, 20);
        });
        await harness.DeliverEndOfPartitionAsync(0, endOffset);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // Reported again after being sought
        getCallbacksCount.Invoke().ShouldBe(0);
        harness.Seeks.ShouldBe([ToOffset(0, End), ToOffset(0, 20)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 20));
        await harness.DeliverEndOfPartitionAsync(0, endOffset);
        await LifecycleHarness.WaitUntilAsync(() => getCallbacksCount.Invoke() == 1);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldNotCatchUpBeforeProcessingFirstRecord_WhenEndOfPartitionIsPolledWhileStopping()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        Task caughtUpTask = harness.Consumer.WaitUntilCaughtUpAsync();
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));

            return CreatePolledResult(0, 20);
        });
        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 21, true);
        });
        processing.Release.TrySetResult(true);
        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 20));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        caughtUpTask.IsCompleted.ShouldBeFalse();
        getCallbacksCount.Invoke().ShouldBe(0);

        await harness.DeliverEndOfPartitionAsync(0, 21);
        await caughtUpTask.WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => getCallbacksCount.Invoke() == 1);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The end of the partition can be returned at the offset of the record that the channel was started from
    [Theory]
    [InlineData(21, false)]
    [InlineData(21, true)]
    [InlineData(20, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldDropLaterResult_WhenChannelIsStartedFromFirstRecordWhilePolling(
        long laterOffset,
        bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));

            return CreatePolledResult(0, 20);
        });
        await harness.PollAsync(() =>
        {
            processing.Release.TrySetResult(true);
            LifecycleHarness.WaitUntilAsync(() =>
                    harness.Channels.GetChannel(channel.TopicPartition) is { IsEnding: false } newChannel && newChannel != channel)
                .Wait(Timeout)
                .ShouldBeTrue();

            return CreatePolledResult(0, laterOffset, isEndOfPartition);
        });
        await harness.PollAsync(() => null);

        // Not lost: it's fetched (or reported) again
        harness.Seeks.ShouldBe([ToOffset(0, End), ToOffset(0, 20), ToOffset(0, 20)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 20), (0, 21));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L, 21L]);
        harness.Errors.ShouldBeEmpty();
    }

    // It might be a record of the previous position, returned while the partition was being sought
    [Theory]
    [InlineData(Beginning, AutoOffsetReset.Latest, false)]
    [InlineData(Beginning, AutoOffsetReset.Latest, true)]
    [InlineData(Unset, AutoOffsetReset.Earliest, false)]
    public async Task Seek_ShouldSeekToBeginningAgain_WhenRecordIsReturnedByRunningPoll(
        long offset,
        AutoOffsetReset autoOffsetReset,
        bool isStopped)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { AutoOffsetReset = autoOffsetReset });
        await harness.StartAsync(0);

        await PollWhileSeekingAsync(harness, offset, CreatePolledResult(0, 5), isStopped);

        GetNativeCalls(harness).ShouldBe(["Seek", "Seek"]);
        harness.Seeks.ShouldBe([ToOffset(0, offset), ToOffset(0, offset)]);

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The end reported by the running poll is probably the one that was reached before the replay
    [Theory]
    [InlineData(Beginning, AutoOffsetReset.Latest, false)]
    [InlineData(Beginning, AutoOffsetReset.Latest, true)]
    [InlineData(Unset, AutoOffsetReset.Earliest, false)]
    public async Task Seek_ShouldAskForEndOfPartitionAgain_WhenItIsReturnedByRunningPollAndPartitionIsSoughtToBeginning(
        long offset,
        AutoOffsetReset autoOffsetReset,
        bool isStopped)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            AutoOffsetReset = autoOffsetReset,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        await harness.StartAsync(0);

        await PollWhileSeekingAsync(harness, offset, CreatePolledResult(0, 5, true), isStopped);

        harness.Seeks.ShouldBe([ToOffset(0, offset), ToOffset(0, offset)]);
        harness.Pauses.ShouldBeEmpty();
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    // Not reported again, and the partition can't be sought to have it reported
    [Theory]
    [InlineData(End, false)]
    [InlineData(End, true)]
    [InlineData(Unset, false)]
    [InlineData(Unset, true)]
    public async Task Seek_ShouldHoldEndOfPartitionReturnedByRunningPoll_WhenOffsetIsLookedUpByClient(long offset, bool isStopped)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        await PollWhileSeekingAsync(harness, offset, CreatePolledResult(0, 5, true), isStopped);
        await LifecycleHarness.WaitUntilAsync(() => getCallbacksCount.Invoke() == 1);

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        GetNativeCalls(harness).ShouldBe(["Seek"]);
        harness.Errors.ShouldBeEmpty();
    }

    // The end returned by the running poll might be the one that was reached before the seek
    [Theory]
    [InlineData(End, "stop")]
    [InlineData(End, "rollback")]
    [InlineData(End, "seek")]
    [InlineData(Unset, "stop")]
    [InlineData(ThirdLast, "rollback")]
    public async Task Seek_ShouldNotStartLookupOver_WhenRestartedAfterEndOfPartitionReturnedByRunningPoll(long offset, string restart)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 1, 0);
        await harness.StartAsync(0, 1);
        await PollWhileSeekingAsync(harness, offset, CreatePolledResult(0, 5, true), false);
        await harness.DeliverAsync((1, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        switch (restart)
        {
            case "stop":
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                await StartAndPollAsync(harness);
                break;
            case "rollback":
                await harness.Consumer.RollbackAsync(harness.Handled.Single());
                break;
            default:
                harness.Seek(ToOffset(1, 7));
                break;
        }

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        harness.Seeks.Where(soughtOffset => soughtOffset.TopicPartition == partition).ShouldBe([ToOffset(0, offset)]);
        harness.Pauses.ShouldNotContain(partition);
        harness.Resumes.ShouldNotContain(partition);

        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldStartAgainFromFirstRecord_WhenOldEndOfPartitionWasReturnedByRunningPoll()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 20);
        await harness.StartAsync(0);
        await PollWhileSeekingAsync(harness, End, CreatePolledResult(0, 5, true), false);
        await harness.DeliverAsync((0, 20));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        processing.Release.TrySetResult(true);
        await StartAndPollAsync(harness);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, End), ToOffset(0, 20)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The callback for an end of partition can seek another partition whose end is still held, which is then dropped
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task EndOfPartition_ShouldBeReadInOrderOfPoll_WhenSeveralAreHeld(int firstPartition, int secondPartition)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset), ToOffset(2, Unset)]);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 1));

        await harness.DeliverEndOfPartitionAsync(firstPartition, 5);
        await harness.DeliverEndOfPartitionAsync(secondPartition, 5);
        processing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => GetReadEnds(harness).Length == 2);

        GetReadEnds(harness).ShouldBe([$"topic[{firstPartition}]@5", $"topic[{secondPartition}]@5"]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task EndOfPartition_ShouldBeReadOnlyOnce_WhenLaterOneIsPolledWhileChannelIsEnding()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset)]);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        // The first one is in the channel, the second one is held
        await harness.DeliverEndOfPartitionAsync(1, 5);
        harness.Seek(ToOffset(0, 1));
        await harness.DeliverEndOfPartitionAsync(1, 6);
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await LifecycleHarness.WaitUntilAsync(() => GetReadEnds(harness).Length > 0);

        GetReadEnds(harness).ShouldBe(["topic[1]@6"]);
        harness.Errors.ShouldBeEmpty();
    }

    // The first end of partition is being notified, the second one is in the buffer and the third one waits for room when the channel ends
    [Fact]
    public async Task Seek_ShouldHoldEndOfPartitionAgain_WhenChannelEndsBeforeMakingRoomForIt()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            BackpressureLimit = 1,
            CatchUpMode = CatchUpMode.KeepConsuming,
            ProcessPartitionsIndependently = false
        });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        Gate callback = new();
        int callbacksCount = 0;
        harness.CallbacksInvoker
            .When(invoker => invoker.Invoke(Arg.Any<Action<IKafkaPartitionEofCallback>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>()))
            .Do(_ =>
            {
                Interlocked.Increment(ref callbacksCount);
                callback.Started.TrySetResult(true);
                callback.Release.Task.Wait(Timeout).ShouldBeTrue();
            });
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset), ToOffset(2, Unset), ToOffset(3, Unset)]);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        foreach (int partition in new[] { 1, 2, 3 })
        {
            await harness.PollAsync(() =>
            {
                harness.Seek(ToOffset(partition, End));

                return CreatePolledResult(partition, 5, true);
            });
        }

        // Polled only once the third one is held
        await harness.PollAsync(() => null);
        processing.Release.TrySetResult(true);

        // Not polled until the third one is dispatched
        Task pendingPoll = harness.PollAsync(() => null);
        await callback.Started.Task.WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.IsPartitionCaughtUp(3));

        harness.Seek(ToOffset(0, 10));
        await pendingPoll;
        callback.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await LifecycleHarness.WaitUntilAsync(() => callbacksCount == 3);

        harness.Seeks.Where(offset => offset.Partition != 0).ShouldBe([ToOffset(1, End), ToOffset(2, End), ToOffset(3, End)]);
        harness.Pauses.ShouldAllBe(partition => partition.Partition == 0);
        harness.Errors.ShouldBeEmpty();
    }

    // The eager revocation doesn't list the partitions added to the assignment by a callback
    [Fact]
    public async Task Seek_ShouldForgetPolledRecord_WhenPartitionIsUnassignedWithoutBeingRevoked()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(1, End));

            return CreatePolledResult(1, 20);
        });

        await harness.PollAsync(() =>
        {
            processing.Release.TrySetResult(true);
            harness.Revoke(0);
            harness.AssignOffsets([ToOffset(0, 7)]);

            return null;
        });
        await harness.DeliverAsync((0, 7));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Any(offset => offset.Offset == 7));

        harness.Handled.Select(offset => offset.AsTopicPartitionOffset()).ShouldBe([ToOffset(0, 0), ToOffset(0, 7)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The end returned by the running poll precedes the seek if any of the last records was polled already: they are returned again, followed
    // by another end. Otherwise there might be nothing left to be read.
    [Theory]
    [InlineData(-2002, 2, false)]
    [InlineData(-2001, 2, false)]
    [InlineData(-2002, 1, false)]
    [InlineData(-2001, 1, true)]
    [InlineData(-2002, 0, true)]
    [InlineData(-2000, 2, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldDropEndOfPartitionReturnedByRunningPoll_WhenAnyOfLastRecordsWasPolled(
        long offset,
        int polledCount,
        bool expectedCaughtUp)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync(0);
        await harness.DeliverAsync([.. Enumerable.Range(0, polledCount).Select(polledOffset => (0, (long)polledOffset))]);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == polledCount);

        await PollWhileSeekingAsync(harness, offset, CreatePolledResult(0, 2, true), false);

        harness.IsPartitionCaughtUp(0).ShouldBe(expectedCaughtUp);

        if (!expectedCaughtUp)
        {
            await harness.DeliverAsync((0, 0), (0, 1));
            await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == polledCount + 2);

            harness.IsPartitionCaughtUp(0).ShouldBeFalse();

            await harness.DeliverEndOfPartitionAsync(0, 2);
        }

        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);

        // Seeking again would skip the records produced in the meantime
        GetNativeCalls(harness).ShouldBe(["Seek"]);
        harness.Errors.ShouldBeEmpty();
    }

    // Neither the record dropped because of a previous seek, nor the one whose offset precedes the assigned one, are ignored
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldDropEndOfPartitionReturnedByRunningPoll_WhenLastRecordWasPolledAtAnotherPosition(bool isDropped)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        await harness.StartAsync([ToOffset(0, isDropped ? 0 : 10)]);

        if (isDropped)
        {
            await PollWhileSeekingAsync(harness, 0, CreatePolledResult(0, 1), false);
            harness.Handled.ShouldBeEmpty();
        }
        else
        {
            await harness.DeliverAsync((0, 1));
            await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        }

        await PollWhileSeekingAsync(harness, -2001, CreatePolledResult(0, 2, true), false);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverAsync((0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    // The last record is still being processed when the partition is sought
    [Fact]
    public async Task Seek_ShouldCatchUp_WhenEndIsReachedAgainAfterLookup()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        harness.Seek(ToOffset(0, Unset));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    // Neither lost nor processed twice
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldProcessRecordOnce_WhenSharedChannelEndsBeforeWritingIt()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        PartitionChannel channel = harness.GetChannel(0);
        harness.OnLog = message =>
        {
            if (!message.StartsWith("Writing message", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            harness.Seek(ToOffset(1, 10));
        };

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));
            LifecycleHarness.WaitUntilAsync(() =>
                    harness.Channels.GetChannel(channel.TopicPartition) is { IsEnding: false } newChannel && newChannel != channel)
                .Wait(Timeout)
                .ShouldBeTrue();

            return CreatePolledResult(0, 20);
        });
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(PolledMessageDroppedLog));
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 20));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.AsTopicPartitionOffset()).ShouldBe([ToOffset(1, 0), ToOffset(0, 20)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldForgetHeldEndOfPartition_WhenRecordIsPolledBeforeRestart()
    {
        await using LifecycleHarness harness = new();
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));

            return CreatePolledResult(0, 20, true);
        });
        await harness.DeliverAsync((0, 20));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 20));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        getCallbacksCount.Invoke().ShouldBe(0);
        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("seek")]
    [InlineData("revocation")]
    [InlineData("reconnection")]
    public async Task Seek_ShouldForgetPolledRecord_WhenPositionIsReplaced(string replacement)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));

            return CreatePolledResult(0, 20);
        });
        await harness.PollAsync(() => null);

        switch (replacement)
        {
            case "seek":
                harness.Seek(ToOffset(0, 7));
                processing.Release.TrySetResult(true);
                break;
            case "revocation":
                await harness.PollAsync(() =>
                {
                    // Not dispatched by this thread before the revocation
                    processing.Release.TrySetResult(true);
                    harness.Revoke(0);
                    harness.AssignOffsets([ToOffset(0, 7)]);

                    return null;
                });
                break;
            default:
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                processing.Release.TrySetResult(true);

                await harness.RaiseClientInitializedAsync(ToOffset(0, Unset));
                await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
                break;
        }

        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 7));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Any(offset => offset.Offset == 7));

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 7L]);
        harness.Errors.ShouldBeEmpty();
    }

    // It was waiting for the channel to make room when the partition was sought
    [Fact]
    public async Task Seek_ShouldDropWaitingEndOfPartition_WhenOffsetIsLookedUpByClient()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            BackpressureLimit = 1,
            CatchUpMode = CatchUpMode.KeepConsuming
        });
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await processing.Started.Task.WaitAsync(Timeout);
        int writtenCount = CountWrittenResults();
        await harness.PollAsync(() => CreatePolledResult(0, 2, true));
        await LifecycleHarness.WaitUntilAsync(() => CountWrittenResults() > writtenCount);

        harness.Seek(ToOffset(0, Unset));
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(PolledMessageDroppedLog));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        getCallbacksCount.Invoke().ShouldBe(0);
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
        GetNativeCalls(harness).ShouldBe(["Seek"]);
        harness.Errors.ShouldBeEmpty();

        // Logged right before waiting for the channel to make room
        int CountWrittenResults() => harness.Logs.Count(log => log.StartsWith("Writing message", StringComparison.Ordinal));
    }

    // It was being handed over to the channel when the partition was sought
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldDropEndOfPartitionBeingWritten_WhenOffsetIsLookedUpByClient()
    {
        await using LifecycleHarness harness = new();
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.OnLog = message =>
        {
            if (!message.StartsWith("Writing message", StringComparison.Ordinal))
                return;

            harness.OnLog = null;
            harness.Seek(ToOffset(0, End));
        };

        await harness.PollAsync(() => CreatePolledResult(0, 5, true));
        await harness.PollAsync(() => null);
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await ProcessRecordAsync(harness, 0, 6);

        harness.OnLog.ShouldBeNull();
        getCallbacksCount.Invoke().ShouldBe(0);
        GetNativeCalls(harness).ShouldBe(["Seek"]);
        harness.Errors.ShouldBeEmpty();
    }

    // The lookup isn't known to be completed until a record is polled
    [Fact]
    public async Task Seek_ShouldHoldEndOfPartition_WhenItIsReportedByLaterPollBeforeRestart()
    {
        await using LifecycleHarness harness = new();
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, End));
        await harness.PollAsync(() => null);

        await harness.DeliverEndOfPartitionAsync(0, 20);
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        await LifecycleHarness.WaitUntilAsync(() => getCallbacksCount.Invoke() == 1);
        GetNativeCalls(harness).ShouldBe(["Seek"]);
        harness.HasLog(PolledMessageDroppedLog).ShouldBeFalse();
        harness.Errors.ShouldBeEmpty();
    }

    // Otherwise the messages produced before the resumed lookup is completed would be skipped
    [Fact]
    public async Task RollbackAsync_ShouldNotPauseOtherPartition_WhenItsPositionIsStillLookedUp()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset)]);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        await harness.WaitUntilRestartedAsync();

        harness.Pauses.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Resumes.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The offsets of a static assignment aren't known to the consumer
    [Fact]
    public async Task RollbackAsync_ShouldNotPauseOtherPartition_WhenNothingWasPolledSinceStaticAssignment()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        harness.Consumer.ResetAssignment([ToOffset(0, Offset.Unset), ToOffset(1, Offset.Unset)]);
        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Pauses.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldSeekToActualOffsetAgain_WhenItReplacesOffsetLookedUpByClient()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, End));

        harness.Seek(ToOffset(0, 5));

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, End), ToOffset(0, 5), ToOffset(0, 5)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The client reports the end of the other partition only once, unless it's paused or sought
    [Theory]
    [InlineData("rollback")]
    [InlineData("seek")]
    [InlineData("stop")]
    public async Task EndOfPartition_ShouldBeReadByNextChannel_WhenSharedChannelEndsBeforeReadingIt(string ending)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset)]);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(1, 5);

        await EndChannelAsync(harness, ending);
        processing.Release.TrySetResult(true);

        if (ending == "stop")
            await harness.StartAgainAsync();

        await harness.WaitUntilRestartedAsync();
        await LifecycleHarness.WaitUntilAsync(() => getCallbacksCount.Invoke() > 0);

        // Read only once, and neither by the next channels
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();
        await ProcessRecordAsync(harness, 1, 6);

        getCallbacksCount.Invoke().ShouldBe(1);
        harness.Pauses.ShouldAllBe(partition => partition.Partition == 0);
        harness.Seeks.ShouldAllBe(offset => offset.Partition == 0);
        harness.Errors.ShouldBeEmpty();
    }

    // Otherwise the next channel would read the end that precedes the new position
    [Theory]
    [InlineData("seek")]
    [InlineData("reassignment")]
    [InlineData("connection")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldNotBeReadByNextChannel_WhenPositionChangesBeforeRestart(string change)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset)]);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(1, 5);

        switch (change)
        {
            case "seek":
                harness.Seek(ToOffset(1, End));
                break;
            case "reassignment":
                PartitionChannel channel = harness.GetChannel(0);
                Task reassignment = harness.PollAsync(() =>
                {
                    harness.Revoke(1);
                    harness.AssignOffsets([ToOffset(1, Unset)]);

                    return null;
                });

                // The revocation waits for the processing, after ending the channel
                await LifecycleHarness.WaitUntilAsync(() => channel.IsEnding);
                processing.Release.TrySetResult(true);
                await reassignment;
                break;
            default:
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                await harness.RaiseClientInitializedAsync(ToOffset(0, Unset), ToOffset(1, Unset));
                await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
                break;
        }

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await ProcessRecordAsync(harness, 1, 6);

        getCallbacksCount.Invoke().ShouldBe(0);
        harness.Errors.ShouldBeEmpty();
    }

    // Reported again because the user paused and resumed the partition
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldBeReadByNextChannel_WhenOnlyThePreviousOneWasRead()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        Gate callback = new();
        int callbacksCount = 0;
        harness.CallbacksInvoker
            .When(invoker => invoker.Invoke(Arg.Any<Action<IKafkaPartitionEofCallback>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>()))
            .Do(_ =>
            {
                if (Interlocked.Increment(ref callbacksCount) != 1)
                    return;

                callback.Started.TrySetResult(true);
                callback.Release.Task.Wait(Timeout).ShouldBeTrue();
            });
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset)]);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(1, 5);
        await harness.DeliverEndOfPartitionAsync(1, 6);
        processing.Release.TrySetResult(true);
        await callback.Started.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(0, 0));
        callback.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.PollAsync(() => null);

        await LifecycleHarness.WaitUntilAsync(() => callbacksCount == 2);
        harness.Errors.ShouldBeEmpty();
    }

    // Nothing else makes the client report it again
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldBeReadAfterNextStart_WhenItIsPolledWhileStopping()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        await harness.StartAsync([ToOffset(0, Unset)]);
        PartitionChannel channel = harness.GetChannel(0);

        await harness.PollAsync(() =>
        {
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            channel.IsEnding.ShouldBeTrue();

            return CreatePolledResult(0, 5, true);
        });
        await harness.StartAgainAsync();
        await harness.PollAsync(() => null);

        await LifecycleHarness.WaitUntilAsync(() => getCallbacksCount.Invoke() == 1);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        await ProcessRecordAsync(harness, 0, 6);

        getCallbacksCount.Invoke().ShouldBe(1);
        GetNativeCalls(harness).ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    // The consumer is stopped and started again while the restart of the channel is pending
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task EndOfPartition_ShouldBeReadByNextChannel_WhenConsumerIsRestartedWhileRestartIsPending()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = false
        });
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync([ToOffset(0, 0), ToOffset(1, Unset)]);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(1, 5);
        PartitionChannel channel = harness.GetChannel(0);

        TaskCompletionSource<bool> releaseRestart = NewSignal();
        HoldRestart(harness, releaseRestart);
        await harness.Consumer.RollbackAsync(harness.Handled.ShouldHaveSingleItem());
        processing.Release.TrySetResult(true);
        await channel.Incarnation!.Dead.WaitAsync(Timeout);

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        releaseRestart.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().All(registered => registered != channel));

        // The end is handed over right before the next poll
        await harness.PollAsync(() => null);
        await ProcessRecordAsync(harness, 1, 6);

        getCallbacksCount.Invoke().ShouldBe(1);
        harness.Errors.ShouldBeEmpty();
    }

    // The offset of the end isn't a position to start from
    [Fact]
    public async Task StartAgain_ShouldNotSeekToEndOfPartition_WhenItWasReadAlready()
    {
        await using LifecycleHarness harness = new();
        Func<int> getCallbacksCount = CountEndOfPartitionCallbacks(harness);
        await harness.StartAsync([ToOffset(0, Unset)]);
        await harness.DeliverEndOfPartitionAsync(0, 5);
        await LifecycleHarness.WaitUntilAsync(() => getCallbacksCount.Invoke() == 1);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();
        await ProcessRecordAsync(harness, 0, 6);

        GetNativeCalls(harness).ShouldBeEmpty();
        getCallbacksCount.Invoke().ShouldBe(1);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldResumePartitionBeforeSeeking_WhenChannelIsRestartingAndOffsetIsLookedUpByClient()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.Consumer.RollbackAsync(harness.Handled.Single());

        harness.Seek(ToOffset(0, End));

        GetNativeCalls(harness).ShouldBe(["Pause", "Resume", "Seek"]);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        GetNativeCalls(harness).ShouldBe(["Pause", "Resume", "Seek"]);
        harness.Errors.ShouldBeEmpty();
    }

    // The failed restart of the shared channel is about to reconnect the client
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldNotDispatchPolledRecord_WhenRestartOfSharedChannelFailed()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        Gate failedRestart = new();
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.OnLog = message =>
        {
            if (!message.StartsWith(RestartFailedLog, StringComparison.Ordinal))
                return;

            failedRestart.Started.TrySetResult(true);
            failedRestart.Release.Task.Wait(Timeout);
        };

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(1, End));
            harness.Client.When(client => client.Seek(ToOffset(0, 0))).Do(_ => throw new KafkaException(ErrorCode.Local_State));
            processing.Release.TrySetResult(true);
            failedRestart.Started.Task.Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(1, 20);
        });
        await harness.PollAsync(() => null);
        failedRestart.Release.TrySetResult(true);

        harness.Channels.GetRegisteredChannels().ShouldBeEmpty();
        harness.Handled.ShouldHaveSingleItem();
        harness.Errors.ShouldHaveSingleItem().ShouldStartWith(RestartFailedLog);
    }

    // The position would be lost with the connection, without notice
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is executed before the harness is disposed")]
    public async Task Seek_ShouldThrow_WhenClientIsDisconnecting(int partition)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        harness.Status = ClientStatus.Disconnecting;

        Action act = () => harness.Consumer.Seek(ToOffset(partition, End));

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
        harness.Seeks.ShouldBeEmpty();
        harness.GetChannel(0).IsEnding.ShouldBeFalse();
    }

    // The client starts disconnecting before the running poll returns, but a Disconnecting handler fails and the connection survives
    [Theory]
    [InlineData(End, false, new[] { End, 20 })]
    [InlineData(End, true, new[] { End })]
    [InlineData(Beginning, false, new[] { Beginning, Beginning })]
    [InlineData(Beginning, true, new[] { Beginning })]
    public async Task StartAgain_ShouldContinueFromSoughtPosition_WhenDisconnectStartedDuringPollFailed(
        long offset,
        bool isReturnedBeforeSeek,
        long[] expectedSeeks)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        ConsumeResult<byte[]?, byte[]?> polledResult = CreatePolledResult(0, 20);

        if (isReturnedBeforeSeek)
            harness.Positions.ReturnBeforeSeek(polledResult);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, offset));
            BeginDisconnect(harness);

            return polledResult;
        });
        await StartAgainAfterFailedDisconnectAsync(harness);

        harness.Seeks.ShouldBe(expectedSeeks.Select(expectedSeek => ToOffset(0, expectedSeek)));
        harness.Paused.ShouldBeEmpty();

        await ProcessRecordAsync(harness, 0, 20);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAgain_ShouldStartFromFirstRecord_WhenDisconnectStartedDuringLaterPollFailed(bool isEndOfPartition)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, End));

            return CreatePolledResult(0, 20);
        });
        await harness.PollAsync(() =>
        {
            BeginDisconnect(harness);

            return CreatePolledResult(0, 21, isEndOfPartition);
        });
        processing.Release.TrySetResult(true);
        await StartAgainAfterFailedDisconnectAsync(harness);

        harness.Seeks.ShouldBe([ToOffset(0, End), ToOffset(0, 20)]);
        harness.Paused.ShouldBeEmpty();

        await ProcessRecordAsync(harness, 0, 20);
        await ProcessRecordAsync(harness, 0, 21);

        harness.Handled.Select(handledOffset => handledOffset.Offset.Value).ShouldBe([0L, 20L, 21L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The client returned the record already, and wouldn't return it again with the same connection
    [Theory]
    [InlineData(End)]
    [InlineData(Beginning)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task Seek_ShouldReconnect_WhenCheckingPositionFailsWhileStopping(long offset)
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> reconnecting = NewSignal();
        harness.Client.ReconnectAsync().Returns(_ =>
        {
            reconnecting.TrySetResult(true);

            return ValueTask.CompletedTask;
        });
        await harness.StartAsync(0);
        harness.Client.GetPosition(Arg.Any<TopicPartition>()).Returns(_ => throw new KafkaException(ErrorCode.Local_State));

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, offset));
            harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 20);
        });
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        await reconnecting.Task.WaitAsync(Timeout);
        harness.Handled.ShouldBeEmpty();
    }

    private static void BeginDisconnect(LifecycleHarness harness)
    {
        harness.Status = ClientStatus.Disconnecting;
        harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
    }

    private static async Task StartAgainAfterFailedDisconnectAsync(LifecycleHarness harness)
    {
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        harness.Status = ClientStatus.Initialized;
        await harness.StartAgainAsync();
    }

    // The partition is sought while the poll that returns the result is running
    private static async Task PollWhileSeekingAsync(
        LifecycleHarness harness,
        long offset,
        ConsumeResult<byte[]?, byte[]?> polledResult,
        bool isStopped)
    {
        PartitionChannel channel = harness.GetChannel(0);

        await harness.PollAsync(() =>
        {
            harness.Seek(ToOffset(0, offset));

            if (isStopped)
            {
                harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();
            }
            else
            {
                LifecycleHarness.WaitUntilAsync(() =>
                        harness.Channels.GetChannel(channel.TopicPartition) is { IsEnding: false } newChannel && newChannel != channel)
                    .Wait(Timeout)
                    .ShouldBeTrue();
            }

            return polledResult;
        });

        if (isStopped)
        {
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
            await harness.StartAgainAsync();
        }
        else
        {
            await harness.PollAsync(() => null);
        }
    }

    // Whatever was written to the channel before the record is read by then
    private static string[] GetReadEnds(LifecycleHarness harness)
    {
        const string prefix = "Partition EOF reached: ";

        return [.. harness.Logs.Where(log => log.StartsWith(prefix, StringComparison.Ordinal)).Select(log => log[prefix.Length..].Split(' ')[0])];
    }

    private static async Task ProcessRecordAsync(LifecycleHarness harness, int partition, long offset)
    {
        await harness.DeliverAsync((partition, offset));
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.HandlerCommits.Any(commit => commit.AsTopicPartitionOffset() == ToOffset(partition, offset)));
    }

    private static async Task EndChannelAsync(LifecycleHarness harness, string ending)
    {
        switch (ending)
        {
            case "rollback":
                await harness.Consumer.RollbackAsync(harness.Handled.Single());
                break;
            case "seek":
                harness.Seek(ToOffset(0, 0));
                break;
            default:
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                break;
        }
    }
}
