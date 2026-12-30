// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using System.Transactions;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Sequences;
using Silverback.Storage;
using Xunit;
using IsolationLevel = System.Data.IsolationLevel;

namespace Silverback.Tests.Integration.Kafka.Messaging.Consuming.KafkaOffsetStore;

public partial class KafkaOffsetStoreScopeTests
{
    private static readonly TopicPartition Partition = new("topic1", 1);

    [Fact]
    public async Task StoreOffsetsAsync_ShouldThrow_WhenProcessingHasEnded()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        IKafkaOffsetStore offsetStore = Substitute.For<IKafkaOffsetStore>();
        KafkaOffsetStoreScope scope = new(
            offsetStore,
            ConsumerPipelineContextHelper.CreateSubstitute(
                identifier: new KafkaOffset(Partition, 5),
                sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = incarnation }));

        await scope.StoreOffsetsAsync();
        await incarnation.RunAsync(() => Task.CompletedTask);
        await incarnation.Dead;

        await Should.ThrowAsync<InvalidOperationException>(scope.StoreOffsetsAsync);
        await offsetStore.ReceivedWithAnyArgs(1).StoreOffsetsAsync(null!, null!);
    }

    // The first transaction might have been rolled back, for the subscriber to retry with another one. Npgsql reuses the object of a disposed
    // transaction.
    [Theory]
    [InlineData("enlisted", "enlisted")]
    [InlineData("enlisted", "enlisted with same object")]
    [InlineData("enlisted", "ambient")]
    [InlineData("ambient", "enlisted")]
    [InlineData("ambient", "ambient")]
    public async Task StoreOffsetsAsync_ShouldStoreSameOffsetsAgain_WhenAnotherTransactionIsOpen(string first, string second)
    {
        ScopeHarness harness = new(5);
        TestTransaction transaction = new();

        await StoreInTransactionAsync(first);
        transaction.Rollback();
        await StoreInTransactionAsync(second);

        harness.Stores.Count.ShouldBe(2);

        async Task StoreInTransactionAsync(string kind)
        {
            if (kind == "ambient")
            {
                using TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled);
                await harness.Scope.StoreOffsetsAsync();
                return;
            }

            if (kind != "enlisted with same object")
                transaction = new TestTransaction();
            else
                transaction.BeginAgain();

            harness.Enlist(transaction);
            await harness.Scope.StoreOffsetsAsync();
            harness.Context.ClearStorageTransaction();
        }
    }

    // E.g. by another subscriber of the same message
    [Theory]
    [InlineData("no transaction")]
    [InlineData("same transaction")]
    [InlineData("same transaction, ended")]
    [InlineData("same transaction, disposed")]
    [InlineData("same transaction, ended, not a database one")]
    [InlineData("another transaction, ended")]
    [InlineData("transaction enlisted after")]
    [InlineData("same ambient transaction")]
    [InlineData("same ambient transaction, completed")]
    [InlineData("same ambient transaction, rolled back")]
    [InlineData("same ambient transaction, disposed")]
    [InlineData("another ambient transaction, rolled back")]
    public async Task StoreOffsetsAsync_ShouldNotStoreSameOffsetsAgain_WhenNoOtherTransactionIsOpen(string scenario)
    {
        ScopeHarness harness = new(5);
        TestTransaction transaction = new();

        if (scenario.Contains("not a database one", StringComparison.Ordinal))
            harness.Context.EnlistTransaction(new TestStorageTransaction(new object()));
        else if (scenario.Contains("same transaction", StringComparison.Ordinal) || scenario.Contains("another transaction", StringComparison.Ordinal))
            harness.Enlist(transaction);

        if (scenario.Contains("ambient", StringComparison.Ordinal))
        {
            using TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled);
            await harness.Scope.StoreOffsetsAsync();

            if (scenario.Contains("same ambient transaction, completed", StringComparison.Ordinal))
                transactionScope.Complete();
            else if (scenario.Contains("same ambient transaction, rolled back", StringComparison.Ordinal))
                Transaction.Current!.Rollback();

            if (scenario.Contains("same", StringComparison.Ordinal) && !scenario.Contains("disposed", StringComparison.Ordinal))
                await harness.Scope.StoreOffsetsAsync();
        }
        else
        {
            await harness.Scope.StoreOffsetsAsync();
        }

        if (scenario.Contains("ended", StringComparison.Ordinal))
            transaction.Commit();

        if (scenario.Contains("disposed", StringComparison.Ordinal) || scenario.Contains("another transaction", StringComparison.Ordinal))
            harness.Context.ClearStorageTransaction();

        if (scenario == "another transaction, ended")
            harness.Enlist(transaction);
        else if (scenario == "transaction enlisted after")
            harness.Enlist(new TestTransaction());

        if (scenario == "another ambient transaction, rolled back")
        {
            using TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled);
            Transaction.Current!.Rollback();
            await harness.Scope.StoreOffsetsAsync();
        }

        await harness.Scope.StoreOffsetsAsync();
        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoreOffsetsAsync_ShouldNotStoreSameOffsetsAgain_WhenNestedScopeDoesNotChangeTransaction(bool isEnlisted)
    {
        ScopeHarness harness = new(5);

        if (isEnlisted)
        {
            harness.Enlist(new TestTransaction());
            await harness.Scope.StoreOffsetsAsync();
        }

        using TransactionScope outerScope = new(TransactionScopeAsyncFlowOption.Enabled);

        if (!isEnlisted)
            await harness.Scope.StoreOffsetsAsync();

        using TransactionScope innerScope = new(TransactionScopeAsyncFlowOption.Enabled);
        await harness.Scope.StoreOffsetsAsync();

        harness.Stores.Count.ShouldBe(1);
    }

    // Otherwise it would count as stored, and be left to the next message
    [Fact]
    public async Task StoreCommittedOffsetsAsync_ShouldStoreMessageReceivedWhileSubscriberStores()
    {
        ScopeHarness harness = new(5);
        harness.Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, 5)], [new KafkaOffset(Partition, 6)]);

        await harness.Scope.StoreOffsetsAsync();
        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores[^1].Offset.ShouldBe(6);
    }

    // The store fails, rather than silently leaving them out. What's left is stored with the next message.
    [Fact]
    public async Task StoreOffsetsAsync_ShouldTryToStoreOtherOffsets_WhenTransactionHasEnded()
    {
        ScopeHarness harness = new(5);
        TestTransaction transaction = new();
        harness.Enlist(transaction);
        await harness.Scope.StoreOffsetsAsync();
        transaction.Commit();
        harness.Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, 6)]);

        await harness.Scope.StoreOffsetsAsync();
        harness.Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, 7)]);
        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores.ShouldBe([(5, true), (6, true)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldCoverMessages_WhenSameOffsetsAreStoredAlready()
    {
        ScopeHarness harness = new(5);
        harness.Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, 5), new KafkaOffset("topic1", 2, 7)]);

        await harness.Scope.StoreOffsetsAsync();
        harness.Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, 5)]);
        await harness.Scope.StoreOffsetsAsync();
        await harness.Scope.StoreCommittedOffsetsAsync();

        await harness.OffsetStore.ReceivedWithAnyArgs(1).StoreOffsetsAsync(null!, null!);
    }

    [Fact]
    public async Task StoreCommittedOffsetsAsync_ShouldNotStoreOffsets_WhenSubscriberStoredThemWithOverlappingCalls()
    {
        ScopeHarness harness = new(5);
        ConcurrentQueue<TaskCompletionSource> pendingStores = [];
        harness.OffsetStore.StoreOffsetsAsync(null!, null!).ReturnsForAnyArgs(_ =>
        {
            TaskCompletionSource pendingStore = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingStores.Enqueue(pendingStore);

            return pendingStore.Task;
        });

        Task firstTask = harness.Scope.StoreOffsetsAsync();
        Task secondTask = harness.Scope.StoreOffsetsAsync();
        Task[] tasks = [firstTask, secondTask];
        pendingStores.Reverse().ToList().ForEach(pendingStore => pendingStore.SetResult());

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        await harness.Scope.StoreCommittedOffsetsAsync().WaitAsync(TimeSpan.FromSeconds(10));

        pendingStores.Count.ShouldBe(2);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldStoreEveryPartition_WhenCalledConcurrentlyFromManyThreads()
    {
        ScopeHarness harness = new(0);
        int nextPartition = 0;
        harness.Sequence.GetCommitIdentifiers().Returns(_ =>
            [new KafkaOffset("topic1", System.Threading.Interlocked.Increment(ref nextPartition), 5)]);
        ConcurrentBag<int> storedPartitions = [];
        harness.OffsetStore.StoreOffsetsAsync(null!, null!).ReturnsForAnyArgs(call =>
        {
            foreach (KafkaOffsetUpdate update in call.Arg<IReadOnlyCollection<KafkaOffsetUpdate>>())
            {
                storedPartitions.Add(update.Offset.TopicPartition.Partition.Value);
            }

            return Task.CompletedTask;
        });

        await Parallel.ForAsync(0, 500, async (_, _) => await harness.Scope.StoreOffsetsAsync());

        storedPartitions.Distinct().Count().ShouldBe(500);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoreCommittedOffsetsAsync_ShouldNotStoreOffsets_WhenSubscriberCoveredThem(bool isTransactional)
    {
        ScopeHarness harness = new(5);

        if (isTransactional)
            harness.Enlist(new TestTransaction());

        await harness.Scope.StoreOffsetsAsync();
        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores.Count.ShouldBe(1);
    }

    // A previous message of the partition isn't processed yet, and holds back the offset of the messages received in the meantime
    [Fact]
    public async Task StoreCommittedOffsetsAsync_ShouldNotStoreSameOffsetAgain_WhenSubscriberStoredItOutsideTransaction()
    {
        ScopeHarness harness = new(5);
        await harness.Scope.StoreOffsetsAsync();
        harness.Sequence.GetCommitIdentifiers().Returns(
            [new KafkaOffset(Partition, 5), new KafkaOffset(Partition, 7)],
            [new KafkaOffset(Partition, 5)]);

        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreCommittedOffsetsAsync_ShouldJoinTransaction_WhenStillOpen(bool isStoredBySubscriber)
    {
        ScopeHarness harness = new(5);
        harness.Enlist(new TestTransaction());

        if (isStoredBySubscriber)
        {
            await harness.Scope.StoreOffsetsAsync();
            harness.Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, 6)]);
        }

        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores[^1].ShouldBe((isStoredBySubscriber ? 6 : 5, true));
    }

    [Fact]
    public async Task StoreCommittedOffsetsAsync_ShouldStoreOffsetsOutsideTransaction_WhenEndedWithoutStoringOffsets()
    {
        ScopeHarness harness = new(5);
        TestTransaction transaction = new();
        harness.Enlist(transaction);
        transaction.Commit();

        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores.ShouldBe([(5, false)]);
    }

    [Fact]
    public async Task StoreCommittedOffsetsAsync_ShouldNotStoreOffsets_WhenSequenceIsCanceled()
    {
        ScopeHarness harness = new(5);
        harness.Sequence.IsAborted.Returns(true);
        harness.Sequence.AbortReason.Returns(SequenceAbortReason.ConsumerAborted);

        await harness.Scope.StoreCommittedOffsetsAsync();

        harness.Stores.ShouldBeEmpty();
    }

    // The transaction might have been rolled back, and nothing tells
    [Theory]
    [InlineData("ended")]
    [InlineData("disposed")]
    [InlineData("replaced")]
    [InlineData("object reused")]
    [InlineData("ambient")]
    [InlineData("failed")]
    public async Task StoreCommittedOffsetsAsync_ShouldLeaveOffsetsToNextMessage_WhenSubscriberStoredInEndedTransaction(string scenario)
    {
        ScopeHarness harness = new(5);
        TestTransaction transaction = new();

        if (scenario == "failed")
        {
            harness.OffsetStore.StoreOffsetsAsync(null!, null!)
                .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("Store failed.")), Task.CompletedTask);
        }

        if (scenario == "ambient")
        {
            using TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled);
            await harness.Scope.StoreOffsetsAsync();
        }
        else
        {
            harness.Enlist(transaction);

            if (scenario == "failed")
                await Should.ThrowAsync<InvalidOperationException>(harness.Scope.StoreOffsetsAsync);
            else
                await harness.Scope.StoreOffsetsAsync();

            transaction.Commit();
        }

        if (scenario is "disposed" or "replaced" or "object reused")
            harness.Context.ClearStorageTransaction();

        if (scenario == "object reused")
        {
            transaction.BeginAgain();
            harness.Enlist(transaction);
        }

        if (scenario == "replaced")
            harness.Enlist(new TestTransaction());

        harness.Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, 6)]);
        await harness.Scope.StoreCommittedOffsetsAsync();

        await harness.OffsetStore.ReceivedWithAnyArgs(1).StoreOffsetsAsync(null!, null!);
    }

    [Theory]
    [InlineData("committing", true)]
    [InlineData("committing after ended transaction", true)]
    [InlineData("skipping", true)]
    [InlineData("subscriber", true)]
    [InlineData("subscriber in completed ambient transaction", true)]
    [InlineData("subscriber in transaction", false)]
    [InlineData("subscriber in ambient transaction", false)]
    [InlineData("committing in open transaction", false)]
    [InlineData("committing in ambient transaction", false)]
    [InlineData("skipping in ambient transaction", false)]
    [InlineData("committing failed", false)]
    public async Task Store_ShouldReplaceGreaterOffsetUntilStoredOutsideTransaction(string scenario, bool isCompleted)
    {
        await using AssignedKafkaConsumer kafkaConsumer = new(
            new KafkaConsumerConfiguration { GroupId = "group1" },
            new KafkaOffset(Partition, 5));
        kafkaConsumer.Consumer.ResetAssignment([new TopicPartitionOffset(Partition, 100)]); // The first record precedes it
        await kafkaConsumer.StartAsync();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: kafkaConsumer.Consumer,
            sequenceStore: kafkaConsumer.SequenceStore,
            identifier: new KafkaOffset(Partition, 5));
        ISilverbackContext silverbackContext = context.ServiceProvider.GetRequiredService<SilverbackContext>();
        IKafkaOffsetStore offsetStore = Substitute.For<IKafkaOffsetStore>();
        KafkaOffsetStoreScope scope = new(offsetStore, context);
        TestTransaction transaction = new();

        if (scenario.Contains("transaction", StringComparison.Ordinal) && !scenario.Contains("ambient", StringComparison.Ordinal))
            silverbackContext.EnlistTransaction(new TestStorageTransaction(transaction));

        if (scenario.Contains("ended", StringComparison.Ordinal))
            transaction.Commit();

        if (scenario.Contains("failed", StringComparison.Ordinal))
        {
            offsetStore.StoreOffsetsAsync(null!, null!).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("Store failed.")));
            await Should.ThrowAsync<InvalidOperationException>(StoreAsync);
        }
        else if (scenario.Contains("ambient", StringComparison.Ordinal))
        {
            using TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled);

            if (scenario.Contains("completed", StringComparison.Ordinal))
                transactionScope.Complete();

            await StoreAsync();
        }
        else
        {
            await StoreAsync();
        }

        await offsetStore.Received(1).StoreOffsetsAsync(
            "group1",
            Arg.Is<IReadOnlyCollection<KafkaOffsetUpdate>>(updates =>
                updates.SequenceEqual(new[] { new KafkaOffsetUpdate(new KafkaOffset(Partition, 5), true) })),
            Arg.Any<ISilverbackContext?>());
        (kafkaConsumer.Consumer.GetStorableOffsets(context, true).Single().Replacement == null).ShouldBe(isCompleted);

        Task StoreAsync() => scenario.Split(' ')[0] switch
        {
            "committing" => scope.StoreCommittedOffsetsAsync(),
            "skipping" => scope.StoreSkippedOffsetsAsync(),
            _ => scope.StoreOffsetsAsync()
        };
    }

    private sealed class ScopeHarness
    {
        public ScopeHarness(long offset)
        {
            Sequence.GetCommitIdentifiers().Returns([new KafkaOffset(Partition, offset)]);
            ConsumerPipelineContext pipelineContext = ConsumerPipelineContextHelper.CreateSubstitute(sequence: Sequence);
            Context = pipelineContext.ServiceProvider.GetRequiredService<SilverbackContext>();
            Scope = new KafkaOffsetStoreScope(OffsetStore, pipelineContext);
        }

        public ISequence Sequence { get; } = Substitute.For<ISequence>();

        public IKafkaOffsetStore OffsetStore { get; } = Substitute.For<IKafkaOffsetStore>();

        public ISilverbackContext Context { get; }

        public KafkaOffsetStoreScope Scope { get; }

        // The offset of each call, and whether the context (hence the enlisted transaction) was passed
        public IReadOnlyList<(long Offset, bool HasContext)> Stores =>
        [
            .. OffsetStore.ReceivedCalls().Select(call =>
                (((IReadOnlyCollection<KafkaOffsetUpdate>)call.GetArguments()[1]!).Single().Offset.Offset.Value, call.GetArguments()[2] != null))
        ];

        public void Enlist(TestTransaction transaction) => Context.EnlistTransaction(new TestStorageTransaction(transaction));
    }

    // Like the actual wrapper, it equals another one that wraps the same object
    private sealed record TestStorageTransaction(object UnderlyingTransaction) : IStorageTransaction
    {
        public void Commit() => throw new NotSupportedException();

        public Task CommitAsync() => throw new NotSupportedException();

        public void Rollback() => throw new NotSupportedException();

        public Task RollbackAsync() => throw new NotSupportedException();

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestTransaction : DbTransaction
    {
        private DbConnection? _connection = Substitute.For<DbConnection>();

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => _connection;

        public void BeginAgain() => _connection = Substitute.For<DbConnection>();

        public override void Commit() => _connection = null;

        public override void Rollback() => _connection = null;
    }
}
