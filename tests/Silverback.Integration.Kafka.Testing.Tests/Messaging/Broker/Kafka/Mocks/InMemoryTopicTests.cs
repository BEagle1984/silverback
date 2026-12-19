// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks;

public class InMemoryTopicTests
{
    [Fact]
    public void Constructor_ShouldCreatePartitions()
    {
        InMemoryTopic topic = new("topic", "server", 3, TimeProvider.System);

        topic.Name.ShouldBe("topic");
        topic.BootstrapServers.ShouldBe("server");
        topic.Partitions.Select(partition => partition.Partition.Value).ShouldBe([0, 1, 2]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_ShouldThrow_WhenPartitionsCountIsLessThanOne(int partitions) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new InMemoryTopic("topic", "server", partitions, TimeProvider.System))
            .ParamName.ShouldBe("partitions");

    [Fact]
    public void Push_ShouldAddMessageToPartition()
    {
        InMemoryTopic topic = new("topic", "server", 2, TimeProvider.System);

        topic.Push(1, CreateMessage(1), Guid.Empty).ShouldBe(new Offset(0));
        topic.Push(1, CreateMessage(2), Guid.Empty).ShouldBe(new Offset(1));
        topic.Push(0, CreateMessage(3), Guid.Empty).ShouldBe(new Offset(0));

        topic.Partitions[0].TotalMessagesCount.ShouldBe(1);
        topic.Partitions[1].TotalMessagesCount.ShouldBe(2);
        topic.GetFirstOffset(new Partition(1)).ShouldBe(new Offset(0));
        topic.GetLastOffset(new Partition(1)).ShouldBe(new Offset(1));
        topic.GetLastOffset(new Partition(0)).ShouldBe(new Offset(0));
    }

    [Fact]
    public void GetLastOffset_ShouldReturnUnset_WhenPartitionIsEmpty()
    {
        InMemoryTopic topic = new("topic", "server", 2, TimeProvider.System);

        topic.GetLastOffset(new Partition(0)).ShouldBe(Offset.Unset);
    }

    [Fact]
    public void MessagesCountAndGetAllMessages_ShouldIncludeCommittedMessagesOfAllPartitions()
    {
        InMemoryTopic topic = new("topic", "server", 2, TimeProvider.System);
        Guid transactionalUniqueId = Guid.NewGuid();
        topic.Push(0, CreateMessage(1), Guid.Empty);
        topic.Push(1, CreateMessage(2), Guid.Empty);
        topic.Push(1, CreateMessage(3), transactionalUniqueId);

        topic.MessagesCount.ShouldBe(2);
        topic.GetAllMessages().Select(message => message.Value?[0]).ShouldBe([(byte)1, (byte)2], ignoreOrder: true);
    }

    [Fact]
    public void CommitTransaction_ShouldCommitMessagesInAllPartitions()
    {
        InMemoryTopic topic = new("topic", "server", 2, TimeProvider.System);
        Guid transactionalUniqueId = Guid.NewGuid();
        topic.Push(0, CreateMessage(1), transactionalUniqueId);
        topic.Push(1, CreateMessage(2), transactionalUniqueId);
        topic.Push(1, CreateMessage(3), Guid.NewGuid());

        topic.CommitTransaction(transactionalUniqueId);

        topic.MessagesCount.ShouldBe(2);
        topic.GetAllMessages().Select(message => message.Value?[0]).ShouldBe([(byte)1, (byte)2], ignoreOrder: true);
    }

    [Fact]
    public void AbortTransaction_ShouldDiscardMessagesInAllPartitions()
    {
        InMemoryTopic topic = new("topic", "server", 2, TimeProvider.System);
        Guid transactionalUniqueId = Guid.NewGuid();
        Guid otherTransactionalUniqueId = Guid.NewGuid();
        topic.Push(0, CreateMessage(1), transactionalUniqueId);
        topic.Push(1, CreateMessage(2), transactionalUniqueId);
        topic.Push(1, CreateMessage(3), otherTransactionalUniqueId);

        topic.AbortTransaction(transactionalUniqueId);
        topic.CommitTransaction(transactionalUniqueId);
        topic.CommitTransaction(otherTransactionalUniqueId);

        topic.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([3]);
    }

    private static Message<byte[]?, byte[]?> CreateMessage(byte value) => new() { Value = [value] };
}
