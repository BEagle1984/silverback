// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The rebalance callback is awaited before the harness is disposed")]
    public async Task CooperativeRebalance_ShouldDrainRetainedHandlerBeforeRestarting_WhenSharingOneChannel(bool autoCommit)
    {
        await using PollHarness harness = new(false, true, backpressure: 2, parallelism: 1, autoCommit: autoCommit);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0));
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(1) == 1);
        harness.Client.Commit();

        PartitionChannel original = harness.GetChannel(1)!;
        ProcessingGate active = harness.Block(1, 1);
        active.IgnoreCancellation = true;
        await harness.DeliverAsync((1, 1), (1, 2), (1, 3));
        await active.Started.Task.WaitAsync(Timeout);

        Task rebalance = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        await active.ReaderStopped.Task.WaitAsync(Timeout);

        rebalance.IsCompleted.ShouldBeFalse();
        harness.GetChannel(1).ShouldBeSameAs(original);
        harness.StoredOffset(1).ShouldBe(1, "The active retained record has not completed");

        active.Release.TrySetResult(true);
        await rebalance;

        PartitionChannel replacement = await harness.WaitForRestartAsync(1, original);
        KafkaOffset originalOffset = (KafkaOffset)active.Context!.Envelope.BrokerMessageIdentifier;

        originalOffset.BelongsToChannel(replacement.InstanceId).ShouldBeFalse();
        harness.NativeAssignment.ShouldBe([new TopicPartition("topic", 1)]);
        harness.StoredOffset(1).ShouldBe(2, "The record completed while the channel was ending isn't consumed again");
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 1, 2)]);

        harness.Client.ClearReceivedCalls();
        await harness.Consumer.CommitAsync(originalOffset);

        harness.Client.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());

        ProcessingGate replay = harness.Block(1, 2);
        await harness.DeliverAsync((1, 2), (1, 3));
        await replay.Started.Task.WaitAsync(Timeout);

        ((KafkaOffset)replay.Context!.Envelope.BrokerMessageIdentifier).BelongsToChannel(replacement.InstanceId).ShouldBeTrue();

        replay.Release.TrySetResult(true);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(1) == 4);
        harness.Client.Commit();

        harness.Completed.Select(delivery => delivery.Offset).ShouldBe([0L, 1L, 2L, 3L]);
        harness.Completed.ShouldAllBe(delivery => delivery.Partition == 1 && delivery.Epoch == 1);
        harness.CommittedOffset(1).ShouldBe(4);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CooperativeRebalance_ShouldReplayRetainedPartialBatchWithoutAdvancingItsCommit(bool autoCommit)
    {
        await using PollHarness harness = new(false, true, backpressure: 2, parallelism: 1, autoCommit: autoCommit, batchPipeline: true);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync([.. Enumerable.Range(0, 10).Select(offset => (1, (long)offset))]);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(1) == 10);
        harness.Client.Commit();

        PartitionChannel original = harness.GetChannel(1)!;
        await harness.DeliverAsync([.. Enumerable.Range(10, 5).Select(offset => (1, (long)offset))]);
        await PollHarness.WaitUntilAsync(() => harness.Completed.Count == 15);

        await harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });

        await harness.WaitForRestartAsync(1, original);
        harness.NativeAssignment.ShouldBe([new TopicPartition("topic", 1)]);
        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 1, 10)]);
        harness.StoredOffset(1).ShouldBe(10);
        harness.CommittedOffset(1).ShouldBe(10);
        harness.CompletedBatchSizes.ShouldBe([10]);
        harness.Completed.Select(delivery => delivery.Offset).ShouldBe(Enumerable.Range(0, 15).Select(offset => (long)offset));

        await harness.DeliverAsync([.. Enumerable.Range(10, 10).Select(offset => (1, (long)offset))]);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(1) == 20);
        harness.Client.Commit();

        harness.Completed.Select(delivery => delivery.Offset).ShouldBe(Enumerable.Range(0, 15).Concat(Enumerable.Range(10, 10)).Select(offset => (long)offset));
        harness.Completed.Select(delivery => delivery.Offset).Distinct().ShouldBe(Enumerable.Range(0, 20).Select(offset => (long)offset));
        harness.Completed.ShouldAllBe(delivery => delivery.Partition == 1 && delivery.Epoch == 1);
        harness.CompletedBatchSizes.ShouldBe([10, 10]);
        harness.CommittedOffset(1).ShouldBe(20);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The rebalance callback is awaited before the harness is disposed")]
    public async Task CooperativeRebalance_ShouldResumeRetainedPartitionOnRestart_WhenStopDefeatsItsReplay()
    {
        await using PollHarness harness = new(false, true);
        await harness.StartAsync(0, 1);

        ProcessingGate active = harness.Block(1, 0);
        active.SkipCommit = true;
        await harness.DeliverAsync((1, 0), (1, 1));
        await active.Started.Task.WaitAsync(Timeout);

        TaskCompletionSource<bool> releaseRestart = NewSignal();
        harness.BeforeRestart = () => releaseRestart.Task.Wait(Timeout).ShouldBeTrue();

        try
        {
            // The retained partition is paused until the shared channel is replaced
            Task rebalance = harness.PollAsync(() =>
            {
                harness.Revoke(0);

                return null;
            });

            await active.ReaderStopped.Task.WaitAsync(Timeout);
            active.Release.TrySetResult(true);
            await rebalance;

            await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releaseRestart.TrySetResult(true);
        }

        await PollHarness.WaitUntilAsync(() => harness.GetChannel(1) == null);

        harness.Resumes.ShouldBeEmpty();
        harness.Paused.ShouldBe([new TopicPartition("topic", 1)]);

        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 1, 0)]);
        harness.Resumes.ShouldBe([new TopicPartition("topic", 1)]);
        harness.Paused.ShouldBeEmpty();

        await harness.DeliverAsync((1, 0), (1, 1));
        await harness.WaitForCommitAsync(1, 2);

        harness.Completed.Select(delivery => delivery.Offset).ShouldBe([0L, 1L]);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }
}
