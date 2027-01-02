// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task RollbackAsync_ShouldNotFlowCurrentIncarnationIntoRestart()
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<ChannelIncarnation?> firstAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChannelIncarnation?> secondAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChannelIncarnation?> seek = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ => seek.TrySetResult(ChannelIncarnation.Current));

        harness.OnMessage = async (offset, _) =>
        {
            if (firstAttempt.TrySetResult(ChannelIncarnation.Current))
                await harness.Consumer.RollbackAsync(offset);
            else
                secondAttempt.TrySetResult(ChannelIncarnation.Current);
        };

        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        ChannelIncarnation? currentInRestart = await seek.Task.WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);
        await harness.PollAsync(() => null);
        await harness.DeliverAsync((0, 0));

        currentInRestart.ShouldBeNull();
        ChannelIncarnation firstIncarnation = (await firstAttempt.Task.WaitAsync(Timeout)).ShouldNotBeNull();
        (await secondAttempt.Task.WaitAsync(Timeout)).ShouldNotBeNull().ShouldNotBe(firstIncarnation);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task CommitAsync_ShouldNotFlowCurrentIncarnationIntoCaughtUpNotification()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        TaskCompletionSource<ChannelIncarnation?> caughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseCommit = NewSignal();
        ChannelIncarnation? currentInCommit = null;
        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(Arg.Any<KafkaConsumerCaughtUpCallbackContext>()).Returns(_ =>
        {
            caughtUp.TrySetResult(ChannelIncarnation.Current);

            return Task.CompletedTask;
        });

        harness.OnMessage = async (offset, cancellationToken) =>
        {
            await releaseCommit.Task.WaitAsync(Timeout, cancellationToken);
            currentInCommit = ChannelIncarnation.Current;
            await harness.Consumer.CommitAsync(offset);
        };

        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        releaseCommit.TrySetResult(true);

        (await caughtUp.Task.WaitAsync(Timeout)).ShouldBeNull();
        currentInCommit.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("rollback", true)]
    [InlineData("revocation", true)]
    [InlineData("seek", false)]
    [InlineData("stop", false)]
    public async Task SubscribersToken_ShouldBeSharedUntilCanceled_WhenChannelIsReplaced(string ending, bool isShared)
    {
        await using LifecycleHarness harness = new();
        ConcurrentQueue<CancellationToken> tokens = new();
        harness.OnMessage = (_, cancellationToken) =>
        {
            tokens.Enqueue(cancellationToken);

            return Task.CompletedTask;
        };

        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await LifecycleHarness.WaitUntilAsync(() => tokens.Count == 1);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => tokens.Count == 2);
        CancellationToken otherPartitionToken = tokens.First();
        CancellationToken firstToken = tokens.Last();

        switch (ending)
        {
            case "rollback":
                await harness.Consumer.RollbackAsync(harness.Handled.Last());
                break;
            case "revocation":
                await harness.PollAsync(() =>
                {
                    harness.Revoke(0);
                    harness.AssignOffsets([new TopicPartitionOffset("topic", 0, 0)]);

                    return null;
                });
                break;
            case "seek":
                harness.Consumer.Seek(ToOffset(0, 0));
                break;
            default:
                await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
                await harness.StartAgainAsync();
                break;
        }

        await harness.WaitUntilRestartedAsync();
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => tokens.Count == 3);
        CancellationToken secondToken = tokens.Last();

        firstToken.ShouldNotBe(otherPartitionToken);
        (secondToken == firstToken).ShouldBe(isShared);
        firstToken.IsCancellationRequested.ShouldBe(!isShared);
        secondToken.IsCancellationRequested.ShouldBeFalse();

        // The code that a subscriber left running after its incarnation ended is canceled by the stop as well
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        tokens.ShouldAllBe(token => token.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The revocation is awaited before the disposal")]
    public async Task OnPartitionsRevoked_ShouldCancelDelaysOfRevokedPartitionsBeforeWaitingForProcessing(bool isIndependent)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = isIndependent,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        TaskCompletionSource<ChannelIncarnation> processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChannelIncarnation> retainedPartitionProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseRetainedPartition = NewSignal();
        TaskCompletionSource<bool> isEndingOnceDelayIsCanceled = NewSignal();

        harness.OnMessage = async (offset, cancellationToken) =>
        {
            ChannelIncarnation incarnation = ChannelIncarnation.Current.ShouldNotBeNull();

            if (offset.TopicPartition.Partition.Value == 1)
            {
                retainedPartitionProcessing.TrySetResult(incarnation);
                await releaseRetainedPartition.Task.WaitAsync(Timeout, cancellationToken);
            }
            else if (processing.TrySetResult(incarnation))
            {
                // Invoked synchronously by the cancellation, before the revocation can proceed. Never disposed, since the callbacks are
                // invoked in reverse order: the delay is interrupted first and the processing can complete before this one is invoked.
                incarnation.DelaysCancellationToken.Register(() => isEndingOnceDelayIsCanceled.TrySetResult(incarnation.IsEnding));

                // Like a retry policy waiting for its delay to elapse
                await Task.Delay(System.Threading.Timeout.Infinite, incarnation.DelaysCancellationToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        };

        await harness.StartAsync(0, 1);
        await harness.DeliverAsync(isIndependent ? [(1, 0), (0, 0)] : [(0, 0)]);
        ChannelIncarnation incarnation = await processing.Task.WaitAsync(Timeout);
        incarnation.DelaysCancellationToken.IsCancellationRequested.ShouldBeFalse();

        // The callback returns only when the processing is completed
        await harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        incarnation.DelaysCancellationToken.IsCancellationRequested.ShouldBeTrue();

        // The reading was already canceled, otherwise another message could be processed before the failed one is consumed again
        (await isEndingOnceDelayIsCanceled.Task.WaitAsync(Timeout)).ShouldBeTrue();

        if (isIndependent)
        {
            ChannelIncarnation retainedIncarnation = await retainedPartitionProcessing.Task.WaitAsync(Timeout);
            retainedIncarnation.DelaysCancellationToken.IsCancellationRequested.ShouldBeFalse();
            retainedIncarnation.IsEnding.ShouldBeFalse();
        }

        releaseRetainedPartition.TrySetResult(true);
    }
}
