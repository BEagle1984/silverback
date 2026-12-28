// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_ShouldLogFailedCheckOnce_WhenPrecedingMessageHasNoOutcome(bool processPartitionsIndependently)
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = processPartitionsIndependently
        });
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((1, 0), (1, 1), (1, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        DeliveryLedger ledger = harness.GetChannel(1).Incarnation.ShouldNotBeNull().Ledger;
        ledger.Skip([Offset(1), Offset(2)]);

        await harness.Consumer.CommitAsync(Offset(1));
        await harness.Consumer.CommitAsync(Offset(2));

        // The offsets are stored anyway
        harness.Stored.Select(offset => offset.Offset.Value).ShouldBe([2L, 3L]);
        harness.FailedChecks.ShouldHaveSingleItem().ShouldEndWith(
            "The offset topic [[1]] @2 is stored by consumer but the messages from the offset 0 have no outcome yet.");

        static KafkaOffset Offset(long offset) => new("topic", 1, offset);
    }

    [Fact]
    public async Task CommitAsync_ShouldNotLogFailedCheck_WhenAllPrecedingMessagesHaveOutcome()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 5));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        harness.GetChannel(0).Incarnation.ShouldNotBeNull().Ledger.Skip([.. harness.Handled]);

        await harness.Consumer.CommitAsync(harness.Handled.Last());

        harness.Stored.ShouldHaveSingleItem().Offset.Value.ShouldBe(6);
        harness.FailedChecks.ShouldBeEmpty();
    }

    // Or a fast reader could resolve the record before it's tracked
    [Fact]
    public async Task OnRecordPolled_ShouldTrackRecordBeforeWritingItToChannel()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        PartitionChannel channel = harness.GetChannel(0);
        List<long?> prefixes = [];
        harness.OnLog = text =>
        {
            if (text.StartsWith("Writing message", StringComparison.Ordinal))
                prefixes.Add(channel.CheckStoredOffset(new TopicPartitionOffset("topic", 0, 1)));
        };

        await harness.DeliverAsync((0, 0));

        prefixes.ShouldBe([0L]);
    }

    [Fact]
    public async Task CommitAsync_ShouldLogFailedCheck_WhenHeldRecordHasNoOutcome()
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (offset, _) =>
            offset.Offset == 0 ? release.Task.WaitAsync(Timeout, CancellationToken.None) : Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);

        // The record belongs to the new position, but the sought channel is still processing the first message
        await harness.PollAsync(() =>
        {
            harness.Seek(new TopicPartitionOffset("topic", 0, Offset.End));

            return CreatePolledResult(0, 20);
        });
        await harness.PollAsync(() => null);
        release.TrySetResult(true);
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);

        await harness.Consumer.CommitAsync(harness.Handled.Last());

        harness.Stored.ShouldHaveSingleItem().Offset.Value.ShouldBe(21);
        harness.FailedChecks.ShouldHaveSingleItem().ShouldContain("from the offset 20");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_ShouldLogFailedCheck_WhenChannelIsEnding(bool isSought)
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (offset, _) =>
            offset.Offset == 2 ? release.Task.WaitAsync(Timeout, CancellationToken.None) : Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        PartitionChannel channel = harness.GetChannel(0);
        Task stopTask = Task.CompletedTask;

        if (isSought)
            harness.Seek(new TopicPartitionOffset("topic", 0, 0));
        else
            stopTask = harness.Consumer.StopAsync().AsTask();

        await LifecycleHarness.WaitUntilAsync(() => channel.IsReadingStopping && channel.IsEnding);
        await harness.Consumer.CommitAsync(harness.Handled.ElementAt(1));

        harness.Stored.Count.ShouldBe(1);
        harness.FailedChecks.ShouldHaveSingleItem().ShouldContain("from the offset 0");

        release.TrySetResult(true);
        await stopTask.WaitAsync(Timeout);
    }

    // There can be any number of them, e.g. if a custom behavior drops the messages
    [Fact]
    public async Task OnRecordProcessed_ShouldKeepOnlyFirstMessageWithoutOutcome()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0), (0, 1), (0, 2), (0, 3));
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Logs.Count(log => log.StartsWith("Reading channel topic[0]", StringComparison.Ordinal)) == 5);

        harness.GetChannel(0).Incarnation.ShouldNotBeNull().Ledger.GetUnexplained()
            .ShouldHaveSingleItem().Identifier.ShouldBe(harness.Handled.First());
    }

    // A logging provider can run any code, e.g. waiting for another thread that calls the consumer
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback runs before the disposal.")]
    public async Task CommitAsync_ShouldLogFailedCheckWithoutHoldingLock_WhenStoringFails()
    {
        await using LifecycleHarness harness = new();
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 2);
        harness.GetChannel(0).Incarnation.ShouldNotBeNull().Ledger.Skip([harness.Handled.Last()]);
        harness.BeforeStore = _ => throw new KafkaException(ErrorCode.Local_State);
        bool? isLockFree = null;
        harness.OnLog = text =>
        {
            if (text.StartsWith("Internal check failed", StringComparison.Ordinal))
            {
                isLockFree = Task.Run(() => harness.Consumer.GetStorableOffsets([], false)).Wait(TimeSpan.FromSeconds(5));
            }
        };

        await Should.ThrowAsync<KafkaException>(async () => await harness.Consumer.CommitAsync(harness.Handled.Last()));

        isLockFree.ShouldBe(true);
        harness.FailedChecks.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("completed", true)]
    [InlineData("completed while stopping", false)]
    [InlineData("completed while sought", false)]
    [InlineData("failed", false)]
    [InlineData("failed while stopping", false)]
    public async Task StopAsync_ShouldLogFailedCheckOnlyIfMessageWasProcessedWithoutOutcome(string scenario, bool isLogged)
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = async (_, _) =>
        {
            await release.Task.WaitAsync(Timeout, CancellationToken.None);

            if (scenario.StartsWith("failed", StringComparison.Ordinal))
                throw new InvalidOperationException("Test");
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 1);
        PartitionChannel channel = harness.GetChannel(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();

        switch (scenario)
        {
            case "completed":
                // The reader waits for the next message only once done with the first one
                release.TrySetResult(true);
                await LifecycleHarness.WaitUntilAsync(() =>
                    harness.Logs.Count(log => log.StartsWith("Reading channel topic[0]", StringComparison.Ordinal)) == 2);
                break;
            case "failed":
                release.TrySetResult(true);
                await incarnation.Dead.WaitAsync(Timeout);
                break;
            case "completed while sought":
                harness.Seek(new TopicPartitionOffset("topic", 0, 5));
                release.TrySetResult(true);
                await incarnation.Dead.WaitAsync(Timeout);
                break;
        }

        Task stopTask = harness.Consumer.StopAsync().AsTask();
        await LifecycleHarness.WaitUntilAsync(() => channel.IsReadingStopping);
        release.TrySetResult(true);
        await stopTask.WaitAsync(Timeout);
        await incarnation.Dead.WaitAsync(Timeout);

        // Logged right after the processing is completed
        if (isLogged)
            await LifecycleHarness.WaitUntilAsync(() => !harness.FailedChecks.IsEmpty);

        incarnation.Ledger.GetUnexplained().Count.ShouldBe(isLogged ? 1 : 0);
        harness.FailedChecks.Count.ShouldBe(isLogged ? 1 : 0);

        if (isLogged)
        {
            harness.FailedChecks.Single().ShouldEndWith(
                "The message topic[0]@0, and maybe others after it, was processed by consumer without an outcome.");
        }
    }
}
