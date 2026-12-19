// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Messages;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks;

public class InMemoryPartitionTests
{
    [Fact]
    public void GetAllMessages_ShouldReturnCommittedMessagesOnly()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Guid transactionalUniqueId = Guid.NewGuid();
        Guid abortedTransactionalUniqueId = Guid.NewGuid();

        partition.Add(CreateMessage(1), Guid.Empty);
        partition.Add(CreateMessage(2), transactionalUniqueId);
        partition.Add(CreateMessage(3), abortedTransactionalUniqueId);
        partition.CommitTransaction(transactionalUniqueId);
        partition.AbortTransaction(abortedTransactionalUniqueId);
        partition.Add(CreateMessage(4), Guid.NewGuid());

        partition.GetAllMessages().Select(message => message.Value![0]).ShouldBe([1, 2]);
    }

    [Fact]
    public void GetAllMessages_ShouldReturnSnapshot()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        partition.Add(CreateMessage(1), Guid.Empty);

        IReadOnlyCollection<Message<byte[]?, byte[]?>> messages = partition.GetAllMessages();
        partition.Add(CreateMessage(2), Guid.Empty);

        messages.Count.ShouldBe(1);
    }

    [Fact]
    public async Task GetAllMessages_ShouldNotThrow_WhenMessagesAreAddedConcurrently()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromSeconds(5));
        CancellationToken cancellationToken = cancellationTokenSource.Token;

        Task producer = Task.Run(
            () =>
            {
                for (int i = 0; i < 10_000 && !cancellationToken.IsCancellationRequested; i++)
                {
                    partition.Add(CreateMessage((byte)i), Guid.Empty);
                }
            });

        while (!producer.IsCompleted)
        {
            Should.NotThrow(() => partition.GetAllMessages());
        }

        await producer;
        partition.GetAllMessages().Count.ShouldBe(partition.TotalMessagesCount);
    }

    [Fact]
    public void Add_ShouldStoreCopyOfValue()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        byte[] value = [1, 2, 3];

        partition.Add(new Message<byte[]?, byte[]?> { Value = value }, Guid.Empty);
        value[0] = 42;

        partition.TryPull(new Offset(0), out ConsumeResult<byte[]?, byte[]?>? result).ShouldBeTrue();
        result.ShouldNotBeNull();
        result.Message.Value.ShouldBe([1, 2, 3]);
        result.Message.Value.ShouldNotBeSameAs(value);
    }

    [Fact]
    public void Add_ShouldSetTimestampOfProducedMessage()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Message<byte[]?, byte[]?> message = CreateMessage(1);

        partition.Add(message, Guid.Empty);

        message.Timestamp.ShouldNotBe(Timestamp.Default);
        partition.GetAllMessages().Single().Timestamp.ShouldBe(message.Timestamp);
    }

    [Fact]
    public void Add_ShouldSetTimestampFromHeader()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Message<byte[]?, byte[]?> message = new()
        {
            Value = [1],
            Headers = new Headers
            {
                { "other", "value"u8.ToArray() },
                { KafkaMessageHeaders.Timestamp, "2026-11-23T10:30:00.0000000Z"u8.ToArray() }
            }
        };

        partition.Add(message, Guid.Empty);

        DateTime expectedTimestamp = new(2026, 11, 23, 10, 30, 0, DateTimeKind.Utc);
        message.Timestamp.UtcDateTime.ShouldBe(expectedTimestamp);
        partition.GetAllMessages().Single().Timestamp.UtcDateTime.ShouldBe(expectedTimestamp);
    }

    [Fact]
    public void Add_ShouldSetCurrentTimestamp_WhenHeadersDoNotContainTimestamp()
    {
        FakeTimeProvider timeProvider = new();
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, timeProvider));
        Message<byte[]?, byte[]?> message = new()
        {
            Value = [1],
            Headers = new Headers { { "other", "value"u8.ToArray() } }
        };

        partition.Add(message, Guid.Empty);

        message.Timestamp.UtcDateTime.ShouldBe(timeProvider.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public void Add_ShouldKeepTimestamp_WhenAlreadySet()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Timestamp timestamp = new(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        Message<byte[]?, byte[]?> message = new()
        {
            Value = [1],
            Timestamp = timestamp
        };

        partition.Add(message, Guid.Empty);

        message.Timestamp.ShouldBe(timestamp);
        partition.GetAllMessages().Single().Timestamp.ShouldBe(timestamp);
    }

    [Fact]
    public void Add_ShouldStoreTombstone()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));

        partition.Add(new Message<byte[]?, byte[]?> { Key = [1], Value = null }, Guid.Empty);

        partition.TryPull(new Offset(0), out ConsumeResult<byte[]?, byte[]?>? result).ShouldBeTrue();
        result.ShouldNotBeNull();
        result.Message.Key.ShouldBe([1]);
        result.Message.Value.ShouldBeNull();
    }

    [Fact]
    public void TryPull_ShouldReturnFalse_WhenMessageIsPartOfPendingTransaction()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        partition.Add(CreateMessage(1), Guid.NewGuid());
        partition.Add(CreateMessage(2), Guid.Empty);

        partition.LastOffset.ShouldBe(new Offset(1));
        partition.TryPull(new Offset(0), out ConsumeResult<byte[]?, byte[]?>? result).ShouldBeFalse();
        result.ShouldBeNull();
    }

    [Fact]
    public void TryPull_ShouldSkipAbortedMessages()
    {
        InMemoryTopic topic = new("topic", "server", 1, TimeProvider.System);
        InMemoryPartition partition = new(0, topic);
        Guid transactionalUniqueId = Guid.NewGuid();
        partition.Add(CreateMessage(1), transactionalUniqueId);
        partition.Add(CreateMessage(2), transactionalUniqueId);
        partition.Add(CreateMessage(3), Guid.Empty);
        partition.AbortTransaction(transactionalUniqueId);

        partition.TryPull(new Offset(0), out ConsumeResult<byte[]?, byte[]?>? result).ShouldBeTrue();

        result.ShouldNotBeNull();
        result.Message.Value.ShouldBe([3]);
        result.Offset.ShouldBe(new Offset(2));
        result.Partition.ShouldBe(new Partition(0));
        result.Topic.ShouldBe("topic");
        result.IsPartitionEOF.ShouldBeFalse();
    }

    [Fact]
    public void TryPull_ShouldReturnFalse_WhenOnlyAbortedMessagesFollow()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Guid transactionalUniqueId = Guid.NewGuid();
        partition.Add(CreateMessage(1), Guid.Empty);
        partition.Add(CreateMessage(2), transactionalUniqueId);
        partition.AbortTransaction(transactionalUniqueId);

        partition.TryPull(new Offset(1), out ConsumeResult<byte[]?, byte[]?>? result).ShouldBeFalse();
        result.ShouldBeNull();
    }

    [Fact]
    public void CommitTransaction_ShouldUpdateCountAndLastOffset()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Guid transactionalUniqueId = Guid.NewGuid();
        partition.Add(CreateMessage(1), transactionalUniqueId);
        partition.Add(CreateMessage(2), transactionalUniqueId);

        partition.TotalMessagesCount.ShouldBe(0);
        partition.LastOffset.ShouldBe(Offset.Unset);

        partition.CommitTransaction(transactionalUniqueId);

        partition.TotalMessagesCount.ShouldBe(2);
        partition.LastOffset.ShouldBe(new Offset(1));
        partition.TryPull(new Offset(0), out ConsumeResult<byte[]?, byte[]?>? result).ShouldBeTrue();
        result.ShouldNotBeNull();
        result.Message.Value.ShouldBe([1]);
    }

    [Fact]
    public void CommitTransaction_ShouldNotChangeOtherTransactions_WhenTransactionIsUnknown()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Guid transactionalUniqueId = Guid.NewGuid();
        partition.Add(CreateMessage(1), transactionalUniqueId);

        partition.CommitTransaction(Guid.NewGuid());

        partition.TotalMessagesCount.ShouldBe(0);
        partition.GetAllMessages().ShouldBeEmpty();

        partition.CommitTransaction(transactionalUniqueId);

        partition.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([1]);
    }

    [Fact]
    public void AbortTransaction_ShouldNotChangeOtherTransactions_WhenTransactionIsUnknown()
    {
        InMemoryPartition partition = new(0, new InMemoryTopic("topic", "server", 1, TimeProvider.System));
        Guid transactionalUniqueId = Guid.NewGuid();
        partition.Add(CreateMessage(1), transactionalUniqueId);

        partition.AbortTransaction(Guid.NewGuid());
        partition.CommitTransaction(transactionalUniqueId);

        partition.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([1]);
    }

    private static Message<byte[]?, byte[]?> CreateMessage(byte value) => new() { Value = [value] };
}
