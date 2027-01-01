// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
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
        harness.HasLog("Offset of partition topic[0] went back to 3, expected 10 or higher").ShouldBe(!isStaticAssignment);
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

    private static async Task DeliverAndWaitAsync(LifecycleHarness harness, params (int Partition, long Offset)[] records)
    {
        int commitsCount = harness.HandlerCommits.Count + records.Length;
        await harness.DeliverAsync(records);
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == commitsCount);
    }

    private static OffsetReplacement? GetReplacement(LifecycleHarness harness, int partition, long offset) =>
        harness.Consumer.GetStorableOffsets(harness.GetContext(partition, offset), true).ShouldHaveSingleItem().Replacement;
}
