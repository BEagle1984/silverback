// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Behaviors;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Callbacks and shutdown complete before the harness is disposed.")]
    public async Task Batch_ShouldPreserveFirstProcessingOrder_WhenShutdownCancelsPollWriteAndPartialBatchReplays(bool independent, bool autoCommit)
    {
        await using PollHarness harness = new(independent, backpressure: 2, autoCommit: autoCommit, batchPipeline: true);
        await harness.StartAsync(0);
        await harness.DeliverAsync([.. Enumerable.Range(0, 10).Select(offset => (0, (long)offset))]);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 10);
        harness.Client.Commit();

        harness.CompletedBatchSizes.ShouldBe([10]);

        // Leave a real batch pending, with 17/18 buffered and the native poll blocked writing 19
        ProcessingGate active = harness.Block(0, 16);
        active.IgnoreCancellation = true;
        await harness.DeliverAsync([.. Enumerable.Range(10, 7).Select(offset => (0, (long)offset))]);
        await active.Started.Task.WaitAsync(Timeout);
        await harness.DeliverAsync((0, 17), (0, 18));
        await harness.PollAsync(() => harness.Record(0, 19));

        Task stop = harness.Consumer.StopAsync().AsTask();
        long[] departingProcessed;

        try
        {
            await harness.PollingStopped.WaitAsync(Timeout);
            stop.IsCompleted.ShouldBeFalse();
            active.Release.TrySetResult(true);
            await stop.WaitAsync(Timeout);
            departingProcessed = [.. harness.Completed.Select(delivery => delivery.Offset)];

            harness.StoredOffset(0).ShouldBe(10, "An unfinished batch must not advance the stored offset");
        }
        catch (Exception exception)
        {
            _output.WriteLine($"Batch shutdown failed: {exception}");
            _output.WriteLine($"Subscriber order: {string.Join(", ", harness.Completed.Select(delivery => delivery.Offset))}");
            _output.WriteLine(string.Join(Environment.NewLine, harness.Logs.TakeLast(30)));

            throw;
        }
        finally
        {
            active.Release.TrySetResult(true);
            await stop.WaitAsync(Timeout);
        }

        long[] expected = [.. Enumerable.Range(0, 20).Select(offset => (long)offset)];
        _output.WriteLine($"Departing subscriber order: {string.Join(", ", departingProcessed)}");

        // The buffered records aren't processed anymore
        departingProcessed.ShouldBe(expected.Take(17));

        harness.Client.Commit();
        long replayFrom = harness.CommittedOffset(0);

        replayFrom.ShouldBe(10);
        harness.CompletedBatchSizes.ShouldBe([10]);

        await harness.StartAsync(0);

        for (long offset = replayFrom; offset < 20; offset++)
        {
            await harness.DeliverAsync((0, offset));
        }

        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 20);
        harness.Client.Commit();

        long[] processed = [.. harness.Completed.Select(delivery => delivery.Offset)];
        _output.WriteLine($"Subscriber order: {string.Join(", ", processed)}; replay starts at {replayFrom}");

        processed.Distinct().ShouldBe(expected, "First processing must remain ordered even across partial-batch replay");
        harness.Completed.Where(delivery => delivery.Epoch == 1).Select(delivery => delivery.Offset).ShouldBe(expected.Take(17));
        harness.Completed.Where(delivery => delivery.Epoch == 2).Select(delivery => delivery.Offset).ShouldBe(expected.Skip(10));
        harness.CompletedBatchSizes.ShouldBe([10, 10]);
        harness.CommittedOffset(0).ShouldBe(20);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldReplayPendingBatchFromItsFirstRecord(bool independent)
    {
        await using PollHarness harness = new(independent, batchPipeline: true);
        await harness.StartAsync(0);
        await harness.DeliverAsync([.. Enumerable.Range(0, 5).Select(offset => (0, (long)offset))]);
        await PollHarness.WaitUntilAsync(() => harness.Starts.Count == 5);

        // The stop aborts the pending batch, whose rollback is ignored while stopping
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        harness.StoredOffset(0).ShouldBe(0);

        await harness.StartAgainAsync();

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);

        await harness.DeliverAsync([.. Enumerable.Range(0, 10).Select(offset => (0, (long)offset))]);
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 10);
        harness.Client.Commit();

        harness.CompletedBatchSizes.ShouldBe([10]);
        harness.Completed.Select(delivery => delivery.Offset)
            .ShouldBe(Enumerable.Range(0, 5).Concat(Enumerable.Range(0, 10)).Select(offset => (long)offset));
        harness.CommittedOffset(0).ShouldBe(10);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.UnsafeCommits.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The batch is completed before the harness is disposed")]
    public async Task Rollback_ShouldReplayCompletedBatch_WhenItIsCanceledWhileFollowingRecordIsRolledBack(bool independent)
    {
        await using PollHarness harness = new(independent, batchPipeline: true, batchMaxWaitTime: TimeSpan.FromMilliseconds(50));
        TaskCompletionSource<bool> batchCompleted = NewSignal();
        TaskCompletionSource<bool> cancelBatch = NewSignal();
        TaskCompletionSource<bool> aborting = NewSignal();
        TaskCompletionSource<bool> restarted = NewSignal();
        harness.AfterBatchEnumerated = async () =>
        {
            harness.AfterBatchEnumerated = null;
            batchCompleted.TrySetResult(true);
            await cancelBatch.Task.WaitAsync(Timeout);

            throw new OperationCanceledException();
        };

        ProcessingGate firstRecord = harness.Block(0, 0);
        firstRecord.Release.TrySetResult(true);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await batchCompleted.Task.WaitAsync(Timeout);

        // The batch completed by its max wait time is still being processed when the next record is rolled back
        ProcessingGate secondRecord = harness.Block(0, 1);
        secondRecord.SkipCommit = true;
        await harness.DeliverAsync((0, 1));
        await secondRecord.Started.Task.WaitAsync(Timeout);

        // The subscriber is canceled right when the channel begins to end, and the handler invoked before rolling back the batch is slow: if the
        // restart doesn't wait for it, the batch is lost
        ConsumerPipelineContext batchContext = firstRecord.Context.ShouldNotBeNull();
        batchContext.TransactionManager.Aborting.AddHandler(async _ =>
        {
            aborting.TrySetResult(true);
            await Task.WhenAny(restarted.Task, Task.Delay(TimeSpan.FromMilliseconds(300)));
        });
        await using CancellationTokenRegistration registration = batchContext.Incarnation.ReadCancellationToken.Register(() =>
        {
            cancelBatch.TrySetResult(true);
            aborting.Task.Wait(Timeout).ShouldBeTrue();
        });
        harness.BeforeSeek = () => restarted.TrySetResult(true);

        await harness.Consumer.RollbackAsync(secondRecord.Context.ShouldNotBeNull().Envelope.BrokerMessageIdentifier);
        await aborting.Task.WaitAsync(Timeout);
        secondRecord.Release.TrySetResult(true);
        await restarted.Task.WaitAsync(Timeout);
        await PollHarness.WaitUntilAsync(() => harness.Resumes.Contains(new TopicPartition("topic", 0)));
        await harness.PollAsync(() => null);

        harness.Seeks.ShouldBe([new TopicPartitionOffset("topic", 0, 0)]);

        await harness.DeliverAsync((0, 0), (0, 1));
        await PollHarness.WaitUntilAsync(() => harness.StoredOffset(0) == 2);

        harness.Completed.Select(delivery => delivery.Offset).ShouldBe([0L, 0L, 1L]);
        harness.UnsafeStores.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }
}
