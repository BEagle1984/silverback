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
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Fact]
    public async Task Seek_ShouldPausePartitionBeforeSeekingUntilChannelIsRestarted()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await processing.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);

        harness.Seek(ToOffset(0, 10));

        channel.IsEnding.ShouldBeTrue();
        channel.Incarnation.ShouldNotBeNull().IsRepositioned.ShouldBeTrue();
        GetNativeCalls(harness).ShouldBe(["Pause", "Seek"]);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        GetNativeCalls(harness).ShouldBe(["Pause", "Seek", "Resume", "Seek"]);
        harness.Seeks.ShouldBe([ToOffset(0, 10), ToOffset(0, 10)]);
        harness.GetChannel(0).Incarnation.ShouldNotBeNull().IsRepositioned.ShouldBeFalse();

        await harness.DeliverAsync((0, 10));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 10L]);
        harness.Stored.ShouldBe([ToOffset(0, 1), ToOffset(0, 11)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The other partition is paused while the channel is being ended: a subscriber that swallows the cancellation must find it repositioned
    [Fact]
    public async Task Seek_ShouldRepositionAndEndChannelBeforeCancelingSubscribers()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        ConcurrentQueue<CancellationToken> tokens = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        TrackTokens(harness, tokens);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        CancellationToken token = tokens.ShouldHaveSingleItem();
        List<(bool IsRepositioned, bool IsEnding, bool IsCanceled)> states = [];
        harness.BeforePause = () => states.Add((incarnation.IsRepositioned, channel.IsEnding, token.IsCancellationRequested));

        harness.Seek(ToOffset(1, 10));
        harness.BeforePause = null;

        states.ShouldBe([(false, false, false), (true, true, false)]);
        token.IsCancellationRequested.ShouldBeTrue();

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_ShouldDropRecordReturnedByRunningPoll(bool isRestarted)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        Gate poll = new();
        Task pendingPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 1);
        });
        await poll.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 10));

        if (isRestarted)
        {
            processing.Release.TrySetResult(true);
            await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);
        }

        poll.Release.TrySetResult(true);
        await pendingPoll;
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(PolledMessageDroppedLog));

        // The native client moves the position after the returned record. If the channel isn't restarted yet, its start seeks it back.
        harness.Seeks.Count.ShouldBe(isRestarted ? 3 : 1);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe(Enumerable.Repeat(ToOffset(0, 10), isRestarted ? 3 : 2));
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 10));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 10L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(10, 1)]
    [InlineData(1, 10)]
    public async Task Seek_ShouldUseLatestOffset_WhenPartitionIsSoughtTwice(long firstOffset, long secondOffset)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(0, firstOffset));
        harness.Seek(ToOffset(0, secondOffset));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // Paused only once: pausing it again could undo the first seek
        GetNativeCalls(harness).ShouldBe(["Pause", "Seek", "Seek", "Resume", "Seek"]);
        harness.Seeks.Last().ShouldBe(ToOffset(0, secondOffset));
        harness.Paused.ShouldBeEmpty();
    }

    // The channel of the second partition is restarted only after the one of the first, and its old message is committed in the meantime
    [Fact]
    public async Task Seek_ShouldWinOverLateCommit_WhenChannelOfAnotherSoughtPartitionIsRestartedFirst()
    {
        await using LifecycleHarness harness = new();
        Gate[] gates = [new(), new()];
        harness.OnMessage = async (offset, _) =>
        {
            Gate gate = gates[offset.TopicPartition.Partition.Value];

            if (gate.Started.TrySetResult(true))
                await gate.Release.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync([ToOffset(0, 5), ToOffset(1, 5)]);
        await harness.DeliverAsync((0, 5), (1, 5));
        await Task.WhenAll(gates.Select(gate => gate.Started.Task)).WaitAsync(Timeout);

        harness.Seek(ToOffset(0, 1));
        harness.Seek(ToOffset(1, 2));
        gates[0].Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Resumes.Contains(LifecycleHarness.ToTopicPartition(0)));

        await harness.Consumer.CommitAsync(harness.Handled.Single(offset => offset.TopicPartition.Partition == 1));
        gates[1].Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.Where(offset => offset.Partition == 1).ShouldBe([ToOffset(1, 2), ToOffset(1, 2)]);
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldOnlySeekClient_WhenPartitionIsNotAssigned()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);

        harness.Seek(ToOffset(1, 10));

        GetNativeCalls(harness).ShouldBe(["Seek"]);
        harness.Seeks.ShouldBe([ToOffset(1, 10)]);
        harness.GetChannel(0).IsEnding.ShouldBeFalse();

        // Not remembered: the partition is then consumed from the assigned offset
        await harness.PollAsync(() =>
        {
            harness.AssignOffsets([ToOffset(1, 3)]);

            return null;
        });
        await harness.PollAsync(() => null);

        harness.Seeks.ShouldBe([ToOffset(1, 10)]);
        harness.Paused.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(10, null)]
    [InlineData(10, "rollback")]
    [InlineData(10, "pause")]
    [InlineData(Beginning, null)]
    [InlineData(Beginning, "rollback")]
    [InlineData(Beginning, "pause")]
    public async Task Seek_ShouldChangeNothing_WhenNativeSeekFails(long offset, string? previousAction)
    {
        await using LifecycleHarness harness = new();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        ConcurrentQueue<CancellationToken> tokens = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        TrackTokens(harness, tokens);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await processing.Started.Task.WaitAsync(Timeout);

        if (previousAction == "rollback")
            await harness.Consumer.RollbackAsync(harness.Handled.Single());
        else if (previousAction == "pause")
            harness.Consumer.Pause([partition]);

        FailNextSeek(harness);
        Should.Throw<KafkaException>(() => harness.Seek(ToOffset(0, offset)));

        tokens.ShouldHaveSingleItem().IsCancellationRequested.ShouldBeFalse();
        harness.GetChannel(0).IsEnding.ShouldBe(previousAction == "rollback");
        harness.GetChannel(0).Incarnation.ShouldNotBeNull().IsRepositioned.ShouldBeFalse();

        // The pause is undone at once, unless the partition was paused already
        harness.Paused.ShouldBe(previousAction == null ? [] : [partition]);

        processing.Release.TrySetResult(true);

        if (previousAction == "pause")
        {
            harness.Consumer.Resume([partition]);
        }
        else if (previousAction == "rollback")
        {
            await harness.WaitUntilRestartedAsync();
            await harness.DeliverAsync((0, 0), (0, 1));
        }

        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Any(commit => commit.Offset == 1));

        harness.Handled.Select(handled => handled.Offset.Value).ShouldBe(previousAction == "rollback" ? [0L, 0L, 1L] : [0L, 1L]);
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(End)]
    public async Task Seek_ShouldNotBeUsedByNextStart_WhenNativeSeekFails(long offset)
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await processing.Started.Task.WaitAsync(Timeout);

        FailNextSeek(harness);
        Should.Throw<KafkaException>(() => harness.Seek(ToOffset(0, offset)));
        harness.Seeks.Clear();

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        processing.Release.TrySetResult(true);
        await StartAndPollAsync(harness);
        await harness.WaitUntilRestartedAsync();

        // The record being processed is never committed
        harness.Seeks.ShouldNotBeEmpty();
        harness.Seeks.ShouldAllBe(soughtOffset => soughtOffset == ToOffset(0, 1));
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(End)]
    public async Task Seek_ShouldNotAffectRecordReturnedByRunningPoll_WhenNativeSeekFails(long offset)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        FailNextSeek(harness);

        await harness.PollAsync(() =>
        {
            Should.Throw<KafkaException>(() => harness.Seek(ToOffset(0, offset)));
            harness.Seeks.Clear();

            return CreatePolledResult(0, 0);
        });
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();

        harness.Handled.ShouldHaveSingleItem().Offset.ShouldBe(new Offset(0));
        harness.Seeks.ShouldBeEmpty();
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldKeepPartitionPausedAtEnd_WhenNativeSeekFails()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await LifecycleHarness.WaitUntilAsync(() => harness.Paused.Contains(partition));
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ => throw new KafkaException(ErrorCode.Local_State));

        Should.Throw<KafkaException>(() => harness.Seek(ToOffset(0, 0)));
        await harness.PollAsync(() => null);
        await harness.PollAsync(() => null);

        // Or the messages produced in the meantime would be consumed past the end
        harness.Paused.ShouldBe([partition]);
        harness.Resumes.ShouldBeEmpty();

        processing.Release.TrySetResult(true);
    }

    [Fact]
    public async Task Seek_ShouldThrowExceptionOfSeek_WhenPauseCannotBeUndone()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ => throw new KafkaException(ErrorCode.Local_State));
        harness.Client.When(client => client.Resume(Arg.Any<IEnumerable<TopicPartition>>()))
            .Do(_ => throw new InvalidOperationException("The consumer is not connected."));

        Should.Throw<KafkaException>(() => harness.Seek(ToOffset(0, 10))).Error.Code.ShouldBe(ErrorCode.Local_State);

        harness.GetChannel(0).IsEnding.ShouldBeFalse();
    }

    [Fact]
    public async Task Seek_ShouldNotSeek_WhenPartitionCannotBePaused()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        harness.BeforePause = () => throw new KafkaException(ErrorCode.Local_State);

        Should.Throw<KafkaException>(() => harness.Seek(ToOffset(0, 10)));

        harness.Seeks.ShouldBeEmpty();
        harness.GetChannel(0).IsEnding.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_ShouldCancelOnlySubscribersOfItsChannel(bool isRolledBack)
    {
        await using LifecycleHarness harness = new();
        ConcurrentQueue<CancellationToken> tokens = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        TrackTokens(harness, tokens);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => tokens.Count == 1);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        CancellationToken otherToken = tokens.First();
        CancellationToken token = tokens.Last();

        // The channel is ending already, but its processing is still running
        if (isRolledBack)
            await harness.Consumer.RollbackAsync(harness.Handled.Last());

        token.IsCancellationRequested.ShouldBeFalse();

        harness.Seek(ToOffset(0, 0));

        token.IsCancellationRequested.ShouldBeTrue();
        otherToken.IsCancellationRequested.ShouldBeFalse();
        harness.GetChannel(1).IsEnding.ShouldBeFalse();

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => tokens.Count == 3);

        // Not the canceled one, not even if the channel is replaced because of a rollback
        tokens.Last().IsCancellationRequested.ShouldBeFalse();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldNotWaitForCallbacksAndLogTheirFailure()
    {
        await using LifecycleHarness harness = new();
        Gate callback = new();
        TaskCompletionSource<bool> canceled = NewSignal();
        harness.OnMessage = async (_, cancellationToken) =>
        {
            // The last registered one is invoked first
            await using CancellationTokenRegistration canceledRegistration = cancellationToken.Register(() => canceled.TrySetResult(true));
            await using CancellationTokenRegistration callbackRegistration = cancellationToken.Register(() =>
            {
                callback.Started.TrySetResult(true);
                callback.Release.Task.Wait(Timeout).ShouldBeTrue();

                throw new InvalidOperationException("Callback failed");
            });
            harness.HandlerCommits.Enqueue(harness.Handled.Last());
            await canceled.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => !harness.HandlerCommits.IsEmpty);

        try
        {
            harness.Seek(ToOffset(0, 10));
            await callback.Started.Task.WaitAsync(Timeout);

            harness.Errors.ShouldBeEmpty();
        }
        finally
        {
            callback.Release.TrySetResult(true);
        }

        await LifecycleHarness.WaitUntilAsync(() => !harness.Errors.IsEmpty);
        await harness.WaitUntilRestartedAsync();

        harness.Errors.ShouldHaveSingleItem().ShouldStartWith("Error occurred canceling the subscribers of the sought partition");
    }

    [Theory]
    [InlineData(true, "commit")]
    [InlineData(false, "commit")]
    [InlineData(true, "rollback")]
    [InlineData(false, "rollback")]
    public async Task Seek_ShouldWinOverOutcomeOfPreviousProcessing(bool isIndependent, string outcome)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = isIndependent,
            ClientSideOffsetStore = Substitute.For<KafkaOffsetStoreSettings>()
        });
        Gate processing = HoldFirstDelivery(harness, 0, 2);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1), (1, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);
        await harness.DeliverAsync((0, 2), (0, 3), (1, 1));
        await processing.Started.Task.WaitAsync(Timeout);
        KafkaOffset processedOffset = harness.Handled.Single(offset => offset.AsTopicPartitionOffset() == ToOffset(0, 2));
        harness.SetStoredOffsets(new KafkaOffset("topic", 0, 3));
        harness.OffsetStore.ClearReceivedCalls();

        harness.Seek(ToOffset(0, 1));

        if (outcome == "commit")
            await harness.Consumer.CommitAsync(processedOffset);
        else
            await harness.Consumer.RollbackAsync(processedOffset);

        harness.Stored.Contains(ToOffset(0, 3)).ShouldBe(outcome == "commit");

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.Where(offset => offset.Partition == 0).ShouldBe([ToOffset(0, 1), ToOffset(0, 1)]);
        harness.OffsetStore.DidNotReceiveWithAnyArgs().GetStoredOffsets(null!);

        // The other partition is consumed again from its first uncommitted record
        harness.Seeks.Where(offset => offset.Partition == 1).ShouldBe(isIndependent ? [] : [ToOffset(1, 1)]);

        // Lower than the last committed one, if it was committed
        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count(offset => offset.TopicPartition.Partition == 0) == 3);

        harness.Handled.Where(offset => offset.TopicPartition.Partition == 0).Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 2L, 1L]);
        harness.Stored.Last(offset => offset.Partition == 0).ShouldBe(ToOffset(0, 2));
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_ShouldWinOverRollback_WhenRestartIsPending(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = isIndependent });
        await harness.StartAsync(0, 1);
        Gate restart = await HoldRestartOfRolledBackChannelAsync(harness);

        harness.Seek(ToOffset(0, 0));
        restart.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.Where(offset => offset.Partition == 0).ShouldBe([ToOffset(0, 0), ToOffset(0, 0)]);
        harness.Paused.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seek_ShouldNotAffectRollback_WhenAnotherPartitionOfChannelIsRolledBack()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = false });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        harness.Seek(ToOffset(1, 10));
        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(1, 10), ToOffset(0, 0), ToOffset(1, 10)], true);
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    // E.g. because the topic was recreated: the offsets already committed must not hold back the ones of the new messages
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchPolledResult_ShouldMovePosition_WhenOffsetWentBack(bool processPartitionsIndependently)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = processPartitionsIndependently
        });
        Gate processing = HoldFirstDelivery(harness, 0, 12);
        await harness.StartAsync([ToOffset(0, 10)]);
        await harness.DeliverAsync((0, 10), (0, 11), (0, 12));
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.DeliverAsync((0, 0));

        harness.HasLog("Offset of partition topic[0] went back to 0, expected 13 or higher").ShouldBeTrue();

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Any(offset => offset.Offset == 1));

        harness.Seeks.ShouldAllBe(offset => offset == ToOffset(0, 0));
        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([10L, 11L, 12L, 0L, 1L]);
        harness.Stored.TakeLast(2).ShouldBe([ToOffset(0, 1), ToOffset(0, 2)]);
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task DispatchPolledResult_ShouldCatchUpWithNewEnd_WhenOffsetWentBack()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Gate processing = HoldFirstDelivery(harness, 0, 2);
        await harness.StartAsync([ToOffset(0, 1)]);
        await harness.DeliverAsync((0, 1), (0, 2));
        await harness.DeliverEndOfPartitionAsync(0, 3);
        await processing.Started.Task.WaitAsync(Timeout);

        await harness.DeliverAsync((0, 0));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2), (0, 3));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Any(offset => offset.Offset == 3));

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(0, 4);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task DispatchPolledResult_ShouldProcessRecordAtOnce_WhenFirstOffsetPrecedesAssignedOne()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync([ToOffset(0, 10)]);

        await harness.DeliverAsync((0, 3));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.HasLog("Offset of partition topic[0] went back to 3, expected 10 or higher").ShouldBeTrue();
        harness.Seeks.ShouldBeEmpty();
        harness.Stored.ShouldBe([ToOffset(0, 4)]);
        harness.Errors.ShouldBeEmpty();
    }

    // The sought offset wins
    [Fact]
    public async Task DispatchPolledResult_ShouldKeepSoughtOffset_WhenLowerOneIsPolledBeforeRestart()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 10);
        await harness.StartAsync([ToOffset(0, 10)]);
        await harness.DeliverAsync((0, 10));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 7));

        await harness.DeliverAsync((0, 3));
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldAllBe(offset => offset == ToOffset(0, 7));
        harness.HasLog("Offset of partition").ShouldBeFalse();
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    // The messages consumed again after seeking back must be committed, also if the seek had to be repeated by the next start
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldCommitMessagesConsumedAgain_WhenSeekOfRestartFailsWhileStopping()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 2);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 0));

        TaskCompletionSource<bool> stopping = NewSignal();
        TaskCompletionSource<Task> stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnLog = log =>
        {
            if (log.StartsWith("Stopping consumer...", StringComparison.Ordinal))
                stopping.TrySetResult(true);
        };
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ =>
        {
            if (stop.Task.IsCompleted)
                return;

            stop.SetResult(Task.Run(() => harness.Consumer.StopAsync().AsTask()));
            stopping.Task.Wait(Timeout).ShouldBeTrue();

            throw new KafkaException(ErrorCode.Local_State);
        });

        processing.Release.TrySetResult(true);
        await (await stop.Task.WaitAsync(Timeout)).WaitAsync(Timeout);
        harness.OnLog = null;
        await harness.StartAgainAsync();
        harness.Stored.Clear();
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);

        harness.Stored.ShouldBe([ToOffset(0, 1)]);
    }

    // Everything was read already: only the message being processed is missing, and it's skipped
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_ShouldCompleteCatchUp_WhenProcessingOfSkippedMessagesIsCompleted(bool isIndependent)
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
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        harness.Seek(ToOffset(0, 2));
        await harness.PollAsync(() => null);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        processing.Release.TrySetResult(true);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
    }

    // Nothing is being processed anymore
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_ShouldCompleteCatchUpAtOnce_WhenMissingMessagesAreSkippedWhileStopped(bool isProcessingCanceled)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (_, cancellationToken) =>
        {
            processing.TrySetResult(true);
            await release.Task.WaitAsync(Timeout, isProcessingCanceled ? cancellationToken : CancellationToken.None);
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Task.WaitAsync(Timeout);

        if (!isProcessingCanceled)
            release.TrySetResult(true);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        harness.Seek(ToOffset(0, 1));

        harness.IsPartitionCaughtUp(0).ShouldBeTrue();
    }

    [Fact]
    public async Task Seek_ShouldNotCompleteCatchUp_WhenClientDisconnectsBeforeProcessingIsCompleted()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        await processing.Started.Task.WaitAsync(Timeout);
        PartitionChannel channel = harness.GetChannel(0);
        harness.Seek(ToOffset(0, 1));

        harness.Status = ClientStatus.Disconnecting;
        processing.Release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetChannel(channel.TopicPartition) != channel);
        LifecycleHarness.WaitForAssignmentLock(harness.Consumer);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();
    }

    // Paused since the seek, but resumed by the start while Consume is running
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldSeekAgain_WhenRecordIsReturnedByPollRunningAtRestart()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 10));
        await harness.PollAsync(() => null);

        await harness.PollAsync(() =>
        {
            processing.Release.TrySetResult(true);
            SpinWait.SpinUntil(() => !harness.Resumes.IsEmpty, Timeout).ShouldBeTrue();

            return CreatePolledResult(0, 10);
        });
        await harness.PollAsync(() => null);

        harness.Seeks.ShouldBe(Enumerable.Repeat(ToOffset(0, 10), 3));

        await harness.DeliverAsync((0, 10));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 10L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The previous processing outlives the stop, and completes after the partition was sought and the consumer started again
    [Theory]
    [InlineData(true, "stop,seek,start")]
    [InlineData(false, "stop,seek,start")]
    [InlineData(true, "seek,stop,start")]
    [InlineData(false, "seek,stop,start")]
    [InlineData(true, "stop,start,seek")]
    [InlineData(false, "stop,start,seek")]
    public async Task Seek_ShouldTakeEffectAtNextStart_WhenConsumerIsStopped(bool isIndependent, string steps)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { ProcessPartitionsIndependently = isIndependent });
        Gate processing = HoldFirstDelivery(harness, 0, 2);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2), (0, 3));
        await processing.Started.Task.WaitAsync(Timeout);

        foreach (string step in steps.Split(','))
        {
            if (step == "stop")
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            else if (step == "start")
                await StartAndPollAsync(harness);
            else
                harness.Seek(ToOffset(0, 1));
        }

        harness.Paused.ShouldBe([LifecycleHarness.ToTopicPartition(0)]);

        await harness.Consumer.CommitAsync(harness.Handled.Last());
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // Only once by the start
        harness.Seeks.ShouldBe([ToOffset(0, 1), ToOffset(0, 1)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 2L, 1L]);
        harness.Errors.ShouldBeEmpty();
    }

    // No channel is left to be restarted
    [Fact]
    public async Task Seek_ShouldTakeEffectAtNextStart_WhenProcessingIsCompletedAlready()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => harness.Channels.GetRegisteredChannels().Count == 0);
        harness.Stored.Clear();

        harness.Seek(ToOffset(0, 0));
        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 4);

        harness.Seeks.Last().ShouldBe(ToOffset(0, 0));
        harness.Stored.ShouldBe([ToOffset(0, 1)]);
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_ShouldIgnoreRecordReturnedToStoppedConsumer(bool isRestartedBeforeStop)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 20));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        await ReturnPolledResultAfterSeekAndStopAsync(harness, CreatePolledResult(0, 21), 10, isRestartedBeforeStop);
        await harness.StartAgainAsync();

        // The record returned to the stopped consumer isn't taken for one of the new position, to be consumed again from
        harness.Seeks.ShouldAllBe(offset => offset == ToOffset(0, 10));
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((0, 10));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 2);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([20L, 10L]);
        harness.Errors.ShouldBeEmpty();
    }

    // The end that was being returned by the poll belongs to the previous position
    [Theory]
    [InlineData(true, CatchUpMode.KeepConsuming)]
    [InlineData(false, CatchUpMode.KeepConsuming)]
    [InlineData(true, CatchUpMode.Disconnect)]
    [InlineData(false, CatchUpMode.Disconnect)]
    public async Task Seek_ShouldIgnoreEndOfPartitionReturnedToStoppedConsumer(bool isRestartedBeforeStop, CatchUpMode catchUpMode)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = catchUpMode });
        await harness.StartAsync(0);

        await ReturnPolledResultAfterSeekAndStopAsync(harness, CreatePolledResult(0, 3, true), 0, isRestartedBeforeStop);
        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);

        harness.IsPartitionCaughtUp(0).ShouldBeFalse();

        await harness.DeliverEndOfPartitionAsync(0, 1);
        await harness.Consumer.WaitUntilCaughtUpAsync().WaitAsync(Timeout);
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldBeForgotten_WhenPartitionIsReassigned()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);

        PartitionChannel channel = harness.GetChannel(0);
        harness.Seek(ToOffset(0, 10));
        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);
            harness.AssignOffsets([ToOffset(0, 5)]);

            return null;
        });

        // Not restarted before the revocation
        await LifecycleHarness.WaitUntilAsync(() => IsRevocationWaiting(channel));
        processing.Release.TrySetResult(true);
        await rebalance;
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 10)]);
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("assign")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task Seek_ShouldNotBeForgotten_WhenAnotherPartitionIsRebalanced(string change)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        Gate processing = HoldFirstDelivery(harness, 0, 5);
        await harness.StartAsync([ToOffset(0, 5), ToOffset(1, 5)]);
        await harness.DeliverAsync((0, 5));
        await processing.Started.Task.WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 1));

        await harness.PollAsync(() =>
        {
            if (change == "revoke")
                harness.Revoke(1);
            else
                harness.AssignOffsets([ToOffset(2, 5)]);

            return null;
        });

        await harness.Consumer.CommitAsync(harness.Handled.Single());
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // Again by the restart
        harness.Seeks.Where(offset => offset.Partition == 0).ShouldBe([ToOffset(0, 1), ToOffset(0, 1)]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_ShouldBeForgotten_WhenClientIsReconnected(bool isStaticAssignment)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        harness.Seek(ToOffset(0, 10));
        harness.Seeks.Clear();

        // A static assignment raises no callback
        harness.Consumer.ResetAssignment(isStaticAssignment ? [ToOffset(0, Offset.Unset)] : []);
        await harness.RaiseClientInitializedAsync();
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.PollAsync(() =>
        {
            if (!isStaticAssignment)
                harness.AssignOffsets([ToOffset(0, 5)]);

            return null;
        });
        await harness.PollAsync(() => null);

        // The partitions of the new native consumer aren't paused
        harness.Seeks.ShouldBeEmpty();
        harness.Resumes.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    // The offset that the partition was sought to belongs to the previous connection: the record would be dropped without being tracked
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task StartAsync_ShouldSeekBackToFirstRecordOfNewConnection_WhenStoppedAfterSeekAndAgainRightAfterConnecting()
    {
        await using LifecycleHarness harness = new();
        harness.Consumer.ResetAssignment([ToOffset(0, Offset.Unset)]);
        await harness.StartAgainAsync();
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);

        // Sought during the last poll before the stop
        Gate stop = HoldStop(harness);
        Task stopTask = Task.CompletedTask;
        await harness.PollAsync(() =>
        {
            harness.Consumer.Seek(ToOffset(0, 5));
            stopTask = Task.Run(() => harness.Consumer.StopAsync().AsTask());
            stop.Started.Task.Wait(Timeout).ShouldBeTrue();

            return null;
        });
        stop.Release.TrySetResult(true);
        await stopTask.WaitAsync(Timeout);

        // Stopped again before the first poll of the new connection
        harness.Consumer.ResetAssignment([]);
        await harness.RaiseClientInitializedAsync();
        harness.Consumer.ResetAssignment([ToOffset(0, Offset.Unset)]);
        stop = new Gate();
        bool isStopping = false;
        harness.OnLog = log =>
        {
            if (log.StartsWith("Stopping consumer...", StringComparison.Ordinal))
            {
                stop.Started.TrySetResult(true);
                stop.Release.Task.Wait(Timeout).ShouldBeTrue();
            }
            else if (log.StartsWith("Starting consume loop", StringComparison.Ordinal) && !isStopping)
            {
                isStopping = true;
                stopTask = Task.Run(() => harness.Consumer.StopAsync().AsTask());
                stop.Started.Task.Wait(Timeout).ShouldBeTrue();
            }
        };

        try
        {
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await harness.PollAsync(() => CreatePolledResult(0, 1));
        }
        finally
        {
            stop.Release.TrySetResult(true);
            await stopTask.WaitAsync(Timeout);
        }

        harness.OnLog = null;
        harness.Seeks.Clear();
        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([ToOffset(0, 1)]);
    }

    private static List<string> GetNativeCalls(LifecycleHarness harness) =>
    [
        .. harness.Client.ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Where(name => name is nameof(IConfluentConsumerWrapper.Pause)
                or nameof(IConfluentConsumerWrapper.Resume)
                or nameof(IConfluentConsumerWrapper.Seek))
    ];

    private static void FailNextSeek(LifecycleHarness harness)
    {
        bool isFailing = true;
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ =>
        {
            if (!isFailing)
                return;

            isFailing = false;
            throw new KafkaException(ErrorCode.Local_State);
        });
    }

    private static void TrackTokens(LifecycleHarness harness, ConcurrentQueue<CancellationToken> tokens)
    {
        Func<KafkaOffset, CancellationToken, Task> onMessage = harness.OnMessage.ShouldNotBeNull();

        harness.OnMessage = (offset, cancellationToken) =>
        {
            tokens.Enqueue(cancellationToken);

            return onMessage(offset, cancellationToken);
        };
    }

    // Without waiting for the channel that is still ending
    private static async Task StartAndPollAsync(LifecycleHarness harness)
    {
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.PollAsync(() => null);
    }

    // The partition is sought, and the consumer stopped, while the poll is about to return the result
    private static async Task ReturnPolledResultAfterSeekAndStopAsync(
        LifecycleHarness harness,
        ConsumeResult<byte[]?, byte[]?> polledResult,
        long offset,
        bool isRestartedBeforeStop)
    {
        PartitionChannel channel = harness.GetChannel(0);
        Gate poll = new();
        Task pendingPoll = harness.PollAsync(() =>
        {
            poll.Started.TrySetResult(true);
            poll.Release.Task.Wait(Timeout).ShouldBeTrue();

            return polledResult;
        });
        await poll.Started.Task.WaitAsync(Timeout);

        try
        {
            if (isRestartedBeforeStop)
            {
                harness.Seek(ToOffset(0, offset));
                await LifecycleHarness.WaitUntilAsync(() =>
                    harness.Channels.GetChannel(channel.TopicPartition) is { IsEnding: false } newChannel && newChannel != channel);
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            }
            else
            {
                await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                harness.Seek(ToOffset(0, offset));
            }
        }
        finally
        {
            poll.Release.TrySetResult(true);
        }

        await pendingPoll;
        await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
    }
}
