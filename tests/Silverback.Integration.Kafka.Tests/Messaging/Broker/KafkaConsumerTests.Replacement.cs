// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Fact]
    public async Task GetStorableOffsets_ShouldNotReplaceStoredOffset_WhenPartitionIsReadOn()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync([ToOffset(0, 5), ToOffset(1, Offset.Beginning)]);

        await DeliverAndWaitAsync(harness, (0, 5), (0, 6), (0, 9), (1, 0));

        GetReplacement(harness, 0, 5).ShouldBeNull();
        GetReplacement(harness, 0, 9).ShouldBeNull();
        GetReplacement(harness, 1, 0).ShouldBeNull();
    }

    [Theory]
    [InlineData("seek")]
    [InlineData("rollback")]
    [InlineData("stop")]
    [InlineData("offset went back")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback is awaited before the harness is disposed")]
    public async Task GetStorableOffsets_ShouldReplaceStoredOffsetUntilCompleted_WhenPartitionIsConsumedAgain(string cause)
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0, 1);
        await DeliverAndWaitAsync(harness, (0, 0), (0, 1), (1, 0));

        switch (cause)
        {
            case "seek":
                harness.Seek(ToOffset(0, 1));
                break;
            case "rollback":
                harness.OnMessage = async (offset, _) => await harness.Consumer.RollbackAsync(offset);
                await harness.DeliverAsync((0, 2));
                await LifecycleHarness.WaitUntilAsync(() => !harness.Seeks.IsEmpty);
                harness.OnMessage = null;
                break;
            case "stop":
                Gate processing = new();
                harness.OnMessage = async (_, _) =>
                {
                    processing.Started.TrySetResult(true);
                    await processing.Release.Task.WaitAsync(Timeout, CancellationToken.None);
                };
                await harness.DeliverAsync((0, 2));
                await processing.Started.Task.WaitAsync(Timeout);
                Task stopping = harness.Consumer.StopAsync().AsTask();
                processing.Release.TrySetResult(true);
                await stopping.WaitAsync(Timeout);
                harness.OnMessage = null;
                await harness.StartAgainAsync();
                break;
            case "offset went back":
                await harness.DeliverAsync((0, 1));
                break;
        }

        await harness.WaitUntilRestartedAsync();
        await DeliverAndWaitAsync(harness, (0, 2), (0, 3), (1, 1));

        OffsetReplacement replacement = GetReplacement(harness, 0, 2).ShouldNotBeNull();
        GetReplacement(harness, 0, 3).ShouldBeSameAs(replacement);
        GetReplacement(harness, 1, 1).ShouldBeNull();

        replacement.Complete();

        GetReplacement(harness, 0, 3).ShouldBeNull();
    }

    [Fact]
    public async Task GetStorableOffsets_ShouldReplaceStoredOffset_WhenConsumerIsStartedAgainWithoutConsumingAnythingAgain()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await DeliverAndWaitAsync(harness, (0, 0), (0, 1), (0, 2));
        harness.Seek(ToOffset(0, 0));
        await harness.WaitUntilRestartedAsync();
        await DeliverAndWaitAsync(harness, (0, 0));
        OffsetReplacement replacement = GetReplacement(harness, 0, 0).ShouldNotBeNull();

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.StartAgainAsync();
        await DeliverAndWaitAsync(harness, (0, 1));

        GetReplacement(harness, 0, 1).ShouldBeSameAs(replacement);
    }

    // The topic might have been recreated: the offset stored for the previous one must not hide the new records at the next connection
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetStorableOffsets_ShouldReplaceStoredOffset_WhenFirstRecordPrecedesStartOffset(bool isStaticAssignment)
    {
        await using LifecycleHarness harness = new();

        if (isStaticAssignment)
        {
            harness.Consumer.ResetAssignment([ToOffset(0, 10), ToOffset(1, 10)]);
            await harness.Consumer.StartAsync();
        }
        else
        {
            await harness.StartAsync([ToOffset(0, 10), ToOffset(1, 10)]);
        }

        await DeliverAndWaitAsync(harness, (0, 3), (0, 4), (1, 10));

        OffsetReplacement replacement = GetReplacement(harness, 0, 3).ShouldNotBeNull();
        GetReplacement(harness, 0, 4).ShouldBeSameAs(replacement);
        GetReplacement(harness, 1, 10).ShouldBeNull();
    }

    // The end of the partition is polled first, e.g. because the topic was recreated and is still empty
    [Fact]
    public async Task GetStorableOffsets_ShouldReplaceStoredOffset_WhenEndOfPartitionIsPolledBeforeFirstRecordOfStaticPartition()
    {
        await using LifecycleHarness harness = new();
        harness.Consumer.ResetAssignment([ToOffset(0, 10)]);
        await harness.Consumer.StartAsync();

        await harness.DeliverEndOfPartitionAsync(0, 0);
        await DeliverAndWaitAsync(harness, (0, 0));

        GetReplacement(harness, 0, 0).ShouldNotBeNull();
    }

    [Fact]
    public async Task GetStorableOffsets_ShouldReplaceStoredOffsetAgain_WhenPreviousReplacementIsCompletedAfterNextSeek()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await DeliverAndWaitAsync(harness, (0, 0), (0, 1));
        harness.Seek(ToOffset(0, 1));
        await harness.WaitUntilRestartedAsync();
        await DeliverAndWaitAsync(harness, (0, 1));
        OffsetReplacement previousReplacement = GetReplacement(harness, 0, 1).ShouldNotBeNull();

        harness.Seek(ToOffset(0, 0));
        await harness.WaitUntilRestartedAsync();
        previousReplacement.Complete();
        await DeliverAndWaitAsync(harness, (0, 0));

        GetReplacement(harness, 0, 0).ShouldNotBeNull().ShouldNotBeSameAs(previousReplacement);
    }

    // What's left of the previous channel must not lower the stored offset
    [Fact]
    public async Task GetStorableOffsets_ShouldNotReplaceStoredOffset_WhenChannelIsEndedBySeek()
    {
        await using LifecycleHarness harness = new();
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await processing.Started.Task.WaitAsync(Timeout);
        ConsumerPipelineContext context = harness.GetContext(0, 1);

        harness.Seek(ToOffset(0, 0));

        harness.Consumer.GetStorableOffsets(context, true).ShouldBe([new StorableOffset(new KafkaOffset("topic", 0, 1), null)]);

        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();
    }

    [Fact]
    public async Task GetStorableOffsets_ShouldNotReplaceStoredOffset_WhenPartitionIsAssignedAgain()
    {
        await using LifecycleHarness harness = new();
        await harness.StartAsync(0);
        await DeliverAndWaitAsync(harness, (0, 0), (0, 1));
        harness.Seek(ToOffset(0, 1));
        await harness.WaitUntilRestartedAsync();

        await harness.PollAsync(() =>
        {
            harness.Revoke(0);
            harness.AssignOffsets([ToOffset(0, 1)]);

            return null;
        });
        await DeliverAndWaitAsync(harness, (0, 1));

        GetReplacement(harness, 0, 1).ShouldBeNull();
    }

    // The offset stored before the partition was sought back or retried isn't the one of the failed commit
    [Theory]
    [InlineData(9, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    [InlineData(0, 1)]
    public async Task Rollback_ShouldSkipStoredRecordsUpToFailedCommitOnly(long storedOffset, long expectedSeekOffset)
    {
        await using LifecycleHarness harness = new(configuration => WithOffsetStore(configuration, true));
        await harness.StartAsync(0);
        await DeliverAndWaitAsync(harness, (0, 0));
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.DeliverAsync((0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Contexts.Count == 3);
        harness.SetStoredOffsets(new KafkaOffset("topic", 0, storedOffset));

        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        await Should.ThrowAsync<KafkaException>(() => harness.Consumer.CommitAsync(harness.Handled.ElementAt(1)).AsTask());
        harness.BeforeStore = null;
        await harness.Consumer.RollbackAsync(harness.Handled.ElementAt(1));
        await harness.WaitUntilRestartedAsync();

        harness.Seeks.ShouldBe([ToOffset(0, expectedSeekOffset)]);
    }

    private static async Task DeliverAndWaitAsync(LifecycleHarness harness, params (int Partition, long Offset)[] records)
    {
        int commitsCount = harness.HandlerCommits.Count + records.Length;
        await harness.DeliverAsync(records);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == commitsCount);
    }

    private static OffsetReplacement? GetReplacement(LifecycleHarness harness, int partition, long offset) =>
        harness.Consumer.GetStorableOffsets(harness.GetContext(partition, offset), true).ShouldHaveSingleItem().Replacement;
}
