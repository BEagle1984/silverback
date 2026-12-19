// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks;

public sealed class InMemoryTransactionManagerTests : IDisposable
{
    private const string BootstrapServers = "PLAINTEXT://mock";

    private readonly InMemoryTopicCollection _topics = new(new MockedKafkaOptions { DefaultPartitionsCount = 1 }, TimeProvider.System);

    private readonly InMemoryTransactionManager _transactionManager;

    private readonly MockedConsumerGroup _consumerGroup;

    public InMemoryTransactionManagerTests()
    {
        _transactionManager = new InMemoryTransactionManager(_topics);
        _consumerGroup = new MockedConsumerGroup("group", BootstrapServers, _topics);
    }

    public static TheoryData<string> TransactionOperations => ["Begin", "Commit", "Abort", "SendOffsets"];

    public static TheoryData<string> PendingTransactionOperations => ["Commit", "Abort", "SendOffsets"];

    [Fact]
    public void InitTransaction_ShouldReturnDifferentIds_WhenTransactionalIdsDiffer()
    {
        Guid transactionalUniqueId1 = _transactionManager.InitTransaction("transactional-id-1");
        Guid transactionalUniqueId2 = _transactionManager.InitTransaction("transactional-id-2");

        transactionalUniqueId1.ShouldNotBe(Guid.Empty);
        transactionalUniqueId2.ShouldNotBe(Guid.Empty);
        transactionalUniqueId2.ShouldNotBe(transactionalUniqueId1);
        _transactionManager.IsTransactionPending(transactionalUniqueId1).ShouldBeFalse();
        _transactionManager.IsTransactionPending(transactionalUniqueId2).ShouldBeFalse();
    }

    [Fact]
    public void InitTransaction_ShouldFencePreviousInstanceAndAbortItsTransaction_WhenTransactionalIdIsInitializedAgain()
    {
        IInMemoryTopic topic = _topics.Get("topic", BootstrapServers);
        Guid fencedUniqueId = _transactionManager.InitTransaction("transactional-id");
        _transactionManager.BeginTransaction(fencedUniqueId);
        topic.Push(0, CreateMessage(1), fencedUniqueId);
        _transactionManager.SendOffsetsToTransaction(fencedUniqueId, [new TopicPartitionOffset("topic", 0, 1)], CreateGroupMetadata());

        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");

        transactionalUniqueId.ShouldNotBe(fencedUniqueId);
        _transactionManager.IsTransactionPending(transactionalUniqueId).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => _transactionManager.CommitTransaction(fencedUniqueId))
            .Message.ShouldBe("The producer has been fenced.");

        _transactionManager.BeginTransaction(transactionalUniqueId);
        topic.Push(0, CreateMessage(2), transactionalUniqueId);
        _transactionManager.CommitTransaction(transactionalUniqueId);

        topic.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([2]);
        _consumerGroup.CommittedOffsets.ShouldBeEmpty();

        // The aborted message is skipped, while a pending one would block the partition
        topic.Partitions[0].TryPull(new Offset(0), out ConsumeResult<byte[]?, byte[]?>? result).ShouldBeTrue();
        result.ShouldNotBeNull();
        result.Offset.ShouldBe(new Offset(1));
        result.Message.Value.ShouldBe([2]);
    }

    [Fact]
    public void IsTransactionPending_ShouldReturnFalse_WhenTransactionsNotInitialized() =>
        _transactionManager.IsTransactionPending(Guid.Empty).ShouldBeFalse();

    [Fact]
    public void IsTransactionPending_ShouldReturnTrue_WhenTransactionBegun()
    {
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");

        _transactionManager.BeginTransaction(transactionalUniqueId);

        _transactionManager.IsTransactionPending(transactionalUniqueId).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsTransactionPending_ShouldReturnFalse_WhenTransactionEnded(bool commit)
    {
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");
        _transactionManager.BeginTransaction(transactionalUniqueId);

        if (commit)
            _transactionManager.CommitTransaction(transactionalUniqueId);
        else
            _transactionManager.AbortTransaction(transactionalUniqueId);

        _transactionManager.IsTransactionPending(transactionalUniqueId).ShouldBeFalse();
    }

    [Fact]
    public void BeginTransaction_ShouldThrow_WhenTransactionIsPending()
    {
        IInMemoryTopic topic = _topics.Get("topic", BootstrapServers);
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");
        _transactionManager.BeginTransaction(transactionalUniqueId);
        topic.Push(0, CreateMessage(1), transactionalUniqueId);

        Should.Throw<InvalidOperationException>(() => _transactionManager.BeginTransaction(transactionalUniqueId))
            .Message.ShouldBe("A transaction is already pending.");

        _transactionManager.CommitTransaction(transactionalUniqueId);
        topic.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([1]);
    }

    [Theory]
    [MemberData(nameof(PendingTransactionOperations))]
    public void Operation_ShouldThrow_WhenTransactionEnded(string operation)
    {
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");
        _transactionManager.BeginTransaction(transactionalUniqueId);
        _transactionManager.CommitTransaction(transactionalUniqueId);

        Should.Throw<InvalidOperationException>(() => Invoke(operation, transactionalUniqueId))
            .Message.ShouldBe("No pending transaction.");
    }

    [Theory]
    [MemberData(nameof(TransactionOperations))]
    public void Operation_ShouldThrow_WhenTransactionsNotInitialized(string operation) =>
        Should.Throw<InvalidOperationException>(() => Invoke(operation, Guid.Empty))
            .Message.ShouldBe("Transactions have not been initialized.");

    [Theory]
    [MemberData(nameof(TransactionOperations))]
    public void Operation_ShouldThrow_WhenProducerIsUnknown(string operation)
    {
        _transactionManager.InitTransaction("transactional-id");

        Should.Throw<InvalidOperationException>(() => Invoke(operation, Guid.NewGuid()))
            .Message.ShouldBe("The producer has been fenced.");
    }

    [Fact]
    public void IsTransactionPending_ShouldThrow_WhenProducerIsUnknown() =>
        Should.Throw<InvalidOperationException>(() => _transactionManager.IsTransactionPending(Guid.NewGuid()))
            .Message.ShouldBe("The producer has been fenced.");

    [Theory]
    [MemberData(nameof(PendingTransactionOperations))]
    public void Operation_ShouldThrow_WhenNoTransactionIsPending(string operation)
    {
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");

        Should.Throw<InvalidOperationException>(() => Invoke(operation, transactionalUniqueId))
            .Message.ShouldBe("No pending transaction.");
    }

    [Fact]
    public void CommitTransaction_ShouldCommitMessagesAndOffsets()
    {
        IInMemoryTopic topic = _topics.Get("topic", BootstrapServers);
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");
        TopicPartitionOffset offset = new("topic", 0, 1);
        _transactionManager.BeginTransaction(transactionalUniqueId);
        topic.Push(0, CreateMessage(1), transactionalUniqueId);
        _transactionManager.SendOffsetsToTransaction(transactionalUniqueId, [offset], CreateGroupMetadata());

        topic.MessagesCount.ShouldBe(0);
        _consumerGroup.CommittedOffsets.ShouldBeEmpty();

        _transactionManager.CommitTransaction(transactionalUniqueId);

        topic.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([1]);
        _consumerGroup.CommittedOffsets.ShouldBe([offset]);
    }

    [Fact]
    public void CommitTransaction_ShouldNotCommitOffsetsOfPreviousTransaction()
    {
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");
        _transactionManager.BeginTransaction(transactionalUniqueId);
        _transactionManager.SendOffsetsToTransaction(
            transactionalUniqueId,
            [new TopicPartitionOffset("topic", 0, 1)],
            CreateGroupMetadata());
        _transactionManager.CommitTransaction(transactionalUniqueId);
        TopicPartitionOffset laterOffset = new("topic", 0, 10);
        _consumerGroup.Commit([laterOffset]);

        _transactionManager.BeginTransaction(transactionalUniqueId);
        _transactionManager.CommitTransaction(transactionalUniqueId);

        _consumerGroup.CommittedOffsets.ShouldBe([laterOffset]);
    }

    [Fact]
    public void AbortTransaction_ShouldDiscardMessagesAndOffsets()
    {
        IInMemoryTopic topic = _topics.Get("topic", BootstrapServers);
        Guid transactionalUniqueId = _transactionManager.InitTransaction("transactional-id");
        _transactionManager.BeginTransaction(transactionalUniqueId);
        topic.Push(0, CreateMessage(1), transactionalUniqueId);
        _transactionManager.SendOffsetsToTransaction(
            transactionalUniqueId,
            [new TopicPartitionOffset("topic", 0, 1)],
            CreateGroupMetadata());

        _transactionManager.AbortTransaction(transactionalUniqueId);
        _transactionManager.BeginTransaction(transactionalUniqueId);
        _transactionManager.CommitTransaction(transactionalUniqueId);

        topic.GetAllMessages().ShouldBeEmpty();
        _consumerGroup.CommittedOffsets.ShouldBeEmpty();
    }

    [Fact]
    public void Transactions_ShouldBeIndependent_WhenTransactionalIdsDiffer()
    {
        IInMemoryTopic topic = _topics.Get("topic", BootstrapServers);
        Guid transactionalUniqueId1 = _transactionManager.InitTransaction("transactional-id-1");
        Guid transactionalUniqueId2 = _transactionManager.InitTransaction("transactional-id-2");
        _transactionManager.BeginTransaction(transactionalUniqueId1);
        _transactionManager.BeginTransaction(transactionalUniqueId2);
        topic.Push(0, CreateMessage(1), transactionalUniqueId1);
        topic.Push(0, CreateMessage(2), transactionalUniqueId2);

        _transactionManager.AbortTransaction(transactionalUniqueId1);
        _transactionManager.CommitTransaction(transactionalUniqueId2);

        topic.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([2]);
    }

    public void Dispose() => _consumerGroup.Dispose();

    private static Message<byte[]?, byte[]?> CreateMessage(byte value) => new() { Value = [value] };

    private MockedConsumerGroupMetadata CreateGroupMetadata() => new(_consumerGroup);

    private void Invoke(string operation, Guid transactionalUniqueId)
    {
        switch (operation)
        {
            case "Begin":
                _transactionManager.BeginTransaction(transactionalUniqueId);
                break;
            case "Commit":
                _transactionManager.CommitTransaction(transactionalUniqueId);
                break;
            case "Abort":
                _transactionManager.AbortTransaction(transactionalUniqueId);
                break;
            case "SendOffsets":
                _transactionManager.SendOffsetsToTransaction(
                    transactionalUniqueId,
                    [new TopicPartitionOffset("topic", 0, 1)],
                    CreateGroupMetadata());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }
}
