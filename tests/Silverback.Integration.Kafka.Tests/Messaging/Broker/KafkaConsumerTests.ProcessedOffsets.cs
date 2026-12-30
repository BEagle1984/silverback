// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Sequences;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

// The offsets stored to the client side offset store or sent to a Kafka transaction
public partial class KafkaConsumerTests
{
    [Fact]
    public async Task GetStorableOffsets_ShouldNeverPassMessageOfOtherTransaction()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(false, (0, 0), (0, 1), (0, 2), (0, 5));

        GetOffsets(0).ShouldBe([0]);
        GetOffsets(1).ShouldBeEmpty();
        harness.Consumer.GetTransactionOffsets(harness.GetContext(0, 1)).Offsets.ShouldBeEmpty();

        await harness.Consumer.CommitAsync(harness.Handled.First());

        // Known also after the message is resolved
        GetOffsets(0).ShouldBe([0]);
        GetOffsets(1).ShouldBe([1]);
        GetOffsets(2).ShouldBeEmpty();

        await harness.Consumer.CommitAsync(harness.Handled.ElementAt(2));

        // The messages that follow are resolved already, up to the last one before the gap
        GetOffsets(1).ShouldBe([4]);
        harness.Consumer.GetTransactionOffsets(harness.GetContext(0, 1)).Offsets.ShouldBe([ToOffset(0, 5)]);

        long[] GetOffsets(long offset) =>
            [.. GetStorableOffsets(harness.Consumer, harness.GetContext(0, offset), true).Select(storable => storable.Offset.Value)];
    }

    [Fact]
    public async Task GetStorableOffsets_ShouldNotPassRolledBackMessage()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(false, (0, 0), (0, 1), (0, 2));
        ConsumerPipelineContext context = harness.GetContext(0, 0);
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (_, _) => release.Task.WaitAsync(Timeout, CancellationToken.None);
        await harness.DeliverAsync((0, 3));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 4);

        // Resolved, but its commit failed
        await harness.Consumer.CommitAsync(harness.Handled.ElementAt(1));
        await harness.Consumer.RollbackAsync(harness.Handled.ElementAt(1));

        GetStorableOffsets(harness.Consumer, context, true).ShouldBe([harness.Handled.First()]);

        release.TrySetResult(true);
    }

    // The messages join the transaction of the sequence once they're processed
    [Fact]
    public async Task GetStorableOffsets_ShouldIncludeOnlyMessagesThatJoinedSequence()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(true, (0, 0), (1, 0), (0, 1), (0, 2), (1, 1));
        ConsumerPipelineContext context = harness.GetContext(0, 0);
        ISequence sequence = Substitute.For<ISequence>();
        sequence.GetRollbackIdentifiers().Returns([.. harness.Handled]);
        context.SetSequence(sequence, true);
        context.JoinTransaction(new KafkaOffset("topic", 0, 1));
        context.JoinTransaction(new KafkaOffset("topic", 1, 0));

        GetStorableOffsets(harness.Consumer, context, true).ShouldBe([new KafkaOffset("topic", 0, 1), new KafkaOffset("topic", 1, 0)]);
        harness.Consumer.GetTransactionOffsets(context).Offsets.ShouldBe([ToOffset(0, 2), ToOffset(1, 1)]);

        // Not to be consumed again, even if the rest of the sequence is missing
        sequence.IsPending.Returns(true);
        GetStorableOffsets(harness.Consumer, context, true).Count.ShouldBe(2);

        sequence.IsPending.Returns(false);
        sequence.IsAborted.Returns(true);
        sequence.AbortReason.Returns(SequenceAbortReason.ConsumerAborted);

        GetStorableOffsets(harness.Consumer, context, true).ShouldBeEmpty();
        harness.Consumer.GetTransactionOffsets(context).Offsets.ShouldBeEmpty();
    }

    // The chunks belong to the transaction of the batch already
    [Fact]
    public async Task GetStorableOffsets_ShouldNotIncludeChunkedMessage_WhenNotAddedToItsSequenceYet()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(false, (0, 0), (0, 1));
        ConsumerPipelineContext context = harness.GetContext(0, 0);
        ISequence sequence = Substitute.For<ISequence>();
        context.SetSequence(sequence, true);
        context.JoinTransaction(new KafkaOffset("topic", 0, 1));

        GetStorableOffsets(harness.Consumer, context, true).ShouldBeEmpty();
        harness.Consumer.GetTransactionOffsets(context).Offsets.ShouldBeEmpty();

        sequence.GetRollbackIdentifiers().Returns([new KafkaOffset("topic", 0, 0), new KafkaOffset("topic", 0, 1)]);

        GetStorableOffsets(harness.Consumer, context, true).ShouldBe([new KafkaOffset("topic", 0, 1)]);
    }

    // The held messages belong to the transaction of the sequence already
    [Fact]
    public async Task GetStorableOffsets_ShouldNotIncludeMessagesHeldBySequence()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(true, (0, 0), (1, 0), (0, 1), (0, 2), (1, 1));
        ConsumerPipelineContext context = harness.GetContext(0, 0);
        ISequence sequence = Substitute.For<ISequence>();
        sequence.GetRollbackIdentifiers().Returns([new KafkaOffset("topic", 0, 0), new KafkaOffset("topic", 1, 0)]);
        sequence.GetCommitIdentifiers().Returns([new KafkaOffset("topic", 0, 1), new KafkaOffset("topic", 1, 0)]);
        context.SetSequence(sequence, true);

        foreach (KafkaOffset offset in harness.Handled)
        {
            context.JoinTransaction(offset);
        }

        GetStorableOffsets(harness.Consumer, context, true).ShouldBe([new KafkaOffset("topic", 0, 1), new KafkaOffset("topic", 1, 0)]);
        harness.Consumer.GetTransactionOffsets(context).Offsets.ShouldBe([ToOffset(0, 2), ToOffset(1, 1)]);
    }

    // The message that started the sequence, and its context, is held while the ones of the other partition are pushed
    [Fact]
    public async Task GetStorableOffsets_ShouldNotIncludeFirstMessage_WhenHeldBySequence()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(true, (0, 0), (1, 0));
        ConsumerPipelineContext context = harness.GetContext(0, 0);
        ISequence sequence = Substitute.For<ISequence>();
        sequence.GetRollbackIdentifiers().Returns([new KafkaOffset("topic", 1, 0)]);
        sequence.GetCommitIdentifiers().Returns([new KafkaOffset("topic", 1, 0)]);
        context.SetSequence(sequence, true);
        context.JoinTransaction(new KafkaOffset("topic", 0, 0));
        context.JoinTransaction(new KafkaOffset("topic", 1, 0));

        GetStorableOffsets(harness.Consumer, context, true).ShouldBe([new KafkaOffset("topic", 1, 0)]);
        harness.Consumer.GetTransactionOffsets(context).Offsets.ShouldBe([ToOffset(1, 1)]);
    }

    // The subscriber of a stream has the context of its first message
    [Fact]
    public async Task GetStorableOffsets_ShouldReturnResolvedPartitionsOfChannel_WhenStreaming()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(true, (0, 0), (1, 0), (0, 1), (2, 0));
        ConsumerPipelineContext context = harness.GetContext(0, 0);
        context.UnboundedSequence = Substitute.For<ISequence>();

        // Not resolved yet, if the subscriber stores its offset before the message is committed
        GetStorableOffsets(harness.Consumer, context, true).ShouldBe([new KafkaOffset("topic", 0, 0)]);

        harness.GetContext(0, 0).ReportOutcome(DeliveryOutcome.Committed);
        harness.GetContext(1, 0).ReportOutcome(DeliveryOutcome.Committed);

        GetStorableOffsets(harness.Consumer, context, true)
            .ShouldBe([new KafkaOffset("topic", 0, 0), new KafkaOffset("topic", 1, 0)], ignoreOrder: true);
        harness.Consumer.GetTransactionOffsets(context).Offsets.ShouldBe([ToOffset(0, 1), ToOffset(1, 1)], ignoreOrder: true);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task GetTransactionOffsets_ShouldThrow_WhenStreamingAndAnyPartitionWasLost()
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(true, (0, 0), (1, 0));
        TaskCompletionSource<bool> release = NewSignal();
        harness.OnMessage = (_, _) => release.Task.WaitAsync(Timeout, CancellationToken.None);
        await harness.DeliverAsync((0, 1));
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == 3);
        ConsumerPipelineContext context = harness.GetContext(0, 0);
        context.UnboundedSequence = Substitute.For<ISequence>();
        harness.GetContext(0, 0).ReportOutcome(DeliveryOutcome.Committed);
        harness.GetContext(1, 0).ReportOutcome(DeliveryOutcome.Committed);

        await LoseAsync(harness, 1);

        KafkaOffset[] storableOffsets = [.. GetStorableOffsets(harness.Consumer, context, true)];
        Exception? transactionException = Record.Exception(() => harness.Consumer.GetTransactionOffsets(context));
        release.TrySetResult(true);

        storableOffsets.ShouldBe([new KafkaOffset("topic", 0, 0)]);
        transactionException.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("topic [[1]]");
    }

    // Unlike the changes done by the subscriber, a skip isn't stored atomically: the message can be consumed again
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is awaited before the harness is disposed")]
    public async Task GetStorableOffsets_ShouldIncludePartitionBeingRevokedOnlyIfRequested(bool includeRevokedPartitions)
    {
        await using LifecycleHarness harness = new();
        harness.Client.GetConsumerGroupMetadata().Returns(Substitute.For<IConsumerGroupMetadata>());
        Gate gate = HoldFirstCommit(harness);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await gate.Started.Task.WaitAsync(Timeout);
        ConsumerPipelineContext context = harness.Contexts.Single();
        ChannelIncarnation incarnation = harness.GetChannel(0).Incarnation.ShouldNotBeNull();

        Task revocation = harness.PollAsync(() =>
        {
            harness.Revoke(0);

            return null;
        });
        await LifecycleHarness.WaitUntilAsync(() => incarnation.IsEnding);

        GetStorableOffsets(harness.Consumer, context, includeRevokedPartitions)
            .ShouldBe(includeRevokedPartitions ? [harness.Handled.Single()] : []);
        harness.Consumer.GetTransactionOffsets(context).Offsets.ShouldBe([ToOffset(0, 1)]);

        gate.Release.TrySetResult(true);
        await revocation;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetStorableOffsets_ShouldRefuseMessagesOfReplacedChannel(bool isStreaming)
    {
        await using LifecycleHarness harness = await StartWithUnresolvedMessagesAsync(false, (0, 0));
        ConsumerPipelineContext context = harness.Contexts.Single();
        PartitionChannel channel = harness.GetChannel(0);

        if (isStreaming)
        {
            context.UnboundedSequence = Substitute.For<ISequence>();
            context.ReportOutcome(DeliveryOutcome.Committed);
        }

        await harness.Consumer.RollbackAsync(harness.Handled.Single());
        await LifecycleHarness.WaitUntilAsync(() =>
            harness.Channels.GetChannel(LifecycleHarness.ToTopicPartition(0)) is { } newChannel && newChannel != channel);

        GetStorableOffsets(harness.Consumer, context, true).ShouldBeEmpty();
        Should.Throw<InvalidOperationException>(() => harness.Consumer.GetTransactionOffsets(context)).Message.ShouldContain("topic [[0]]");
    }

    // The custom behavior might also have disposed of the message on purpose
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the harness is disposed")]
    public async Task HandleMessageAsync_ShouldCommitDroppedMessageUnlessStopping(bool isStopping)
    {
        await using LifecycleHarness harness = new();
        harness.IsDropped = offset =>
        {
            if (isStopping && offset.Offset == 1)
                harness.Consumer.StopAsync(false).AsTask().Wait(Timeout).ShouldBeTrue();

            return offset.Offset == 1;
        };
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1));

        if (isStopping)
            await LifecycleHarness.WaitUntilAsync(() => harness.HasLog(ConsumeLoopStoppedLog));
        else
            await LifecycleHarness.WaitUntilAsync(() => harness.Stored.Count == 2);

        harness.Stored.ShouldBe(isStopping ? [ToOffset(0, 1)] : [ToOffset(0, 1), ToOffset(0, 2)]);
        harness.Logs.Count(log => log.StartsWith("Skipped message dropped by a behavior", StringComparison.Ordinal))
            .ShouldBe(isStopping ? 0 : 1);
    }

    private static async Task<LifecycleHarness> StartWithUnresolvedMessagesAsync(
        bool processPartitionsTogether,
        params (int Partition, long Offset)[] records)
    {
        LifecycleHarness harness = new(configuration => configuration with
        {
            ProcessPartitionsIndependently = !processPartitionsTogether,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky
        });
        harness.Client.GetConsumerGroupMetadata().Returns(Substitute.For<IConsumerGroupMetadata>());
        harness.OnMessage = (_, _) => Task.CompletedTask;
        await harness.StartAsync([.. records.Select(record => record.Partition).Distinct()]);
        await harness.DeliverAsync(records);
        await LifecycleHarness.WaitUntilAsync(() => harness.Handled.Count == records.Length);

        return harness;
    }

    private static IReadOnlyCollection<KafkaOffset> GetStorableOffsets(
        KafkaConsumer consumer,
        ConsumerPipelineContext context,
        bool includeRevokedPartitions) =>
        [.. consumer.GetStorableOffsets(context, includeRevokedPartitions).Select(storableOffset => storableOffset.Offset)];
}
