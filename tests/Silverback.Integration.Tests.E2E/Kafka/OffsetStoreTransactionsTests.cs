// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Storage;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestHost.Database;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class OffsetStoreTransactionsTests : OffsetStoreTestsBase
{
    private bool _mustCommit = true;

    public OffsetStoreTransactionsTests(ITestOutputHelper testOutputHelper, PostgresContainerFixture postgresContainerFixture)
        : base(testOutputHelper, postgresContainerFixture)
    {
    }

    // The transaction is completed by the disposal of the service scope, after the offsets were stored: they must be stored in it, or they
    // would wait for the row that it locks
    [Theory]
    [InlineData(Sqlite, false)]
    [InlineData(Sqlite, true)]
    [InlineData(EntityFramework, false)]
    [InlineData(EntityFramework, true)]
    [InlineData(PostgreSql, false, Traits = ["Dependency", "Docker"])]
    [InlineData(PostgreSql, true, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldStoreOffsetsInTransaction_WhenSubscriberLeavesItOpen(string store, bool isStoredBySubscriber)
    {
        await RunConsumerAsync(
            store,
            builder =>
            {
                builder.Services.AddScoped<UnitOfWork>();
                builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope, UnitOfWork>(HandleMessageAsync);
            });

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope, UnitOfWork unitOfWork)
        {
            await unitOfWork.BeginAsync(await OpenConnectionAsync(), offsetStoreScope, _mustCommit);

            if (isStoredBySubscriber)
                await offsetStoreScope.StoreOffsetsAsync();

            Received.Add(message.ContentEventOne!);
        }

        await ProduceAsync("0", "1", "2");
        await WaitUntilStoredAsync(2);
        StoredOffsets.ShouldBe([2]);

        // The offset is replaced only by the message whose transaction is committed
        _mustCommit = false;
        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));
        await AsyncTestingUtil.WaitAsync(() => Received.Count == 5, Timeout);
        await Consumer.Client.DisconnectAsync();
        StoredOffsets.ShouldBe([2]);

        _mustCommit = true;
        await Consumer.Client.ConnectAsync();
        await ProduceAsync("3");
        await WaitUntilStoredAsync(3);

        Received.ShouldBe(["0", "1", "2", "1", "2", "3"]);
        StoredOffsets.ShouldBe([3]);
    }

    // Npgsql reuses the object of the disposed transaction
    [Theory]
    [InlineData(Sqlite, false)]
    [InlineData(Sqlite, true)]
    [InlineData(EntityFramework, false)]
    [InlineData(EntityFramework, true)]
    [InlineData(PostgreSql, false, Traits = ["Dependency", "Docker"])]
    [InlineData(PostgreSql, true, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldStoreOffsetsInLastTransaction_WhenSubscriberRetriesIt(string store, bool isConnectionReopened)
    {
        await RunConsumerAsync(store, builder => builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            await using DbConnection connection = await OpenConnectionAsync();

            await using (DbTransaction transaction = await connection.BeginTransactionAsync())
            {
                await using IStorageTransaction storageTransaction = offsetStoreScope.EnlistTransaction(transaction);
                await offsetStoreScope.StoreOffsetsAsync();
                await transaction.RollbackAsync();
            }

            if (isConnectionReopened)
            {
                await connection.CloseAsync();
                await connection.OpenAsync();
            }

            await using (DbTransaction transaction = await connection.BeginTransactionAsync())
            {
                await using IStorageTransaction storageTransaction = offsetStoreScope.EnlistTransaction(transaction);
                await offsetStoreScope.StoreOffsetsAsync();
                await transaction.CommitAsync();
            }

            Received.Add(message.ContentEventOne!);
        }

        await ProduceAsync("0");
        await AsyncTestingUtil.WaitAsync(() => Received.Count == 1, Timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        StoredOffsets.ShouldBe([0]);

        await Consumer.Client.ReconnectAsync();
        await ProduceAsync("1");
        await WaitUntilStoredAsync(1);

        Received.ShouldBe(["0", "1"]);
    }

    // The first subscriber doesn't dispose the storage transaction
    [Theory]
    [InlineData(Sqlite)]
    [InlineData(EntityFramework)]
    [InlineData(PostgreSql, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldNotFail_WhenAnotherSubscriberStoresSameOffsetsAfterTransaction(string store)
    {
        await RunConsumerAsync(
            store,
            builder => builder
                .AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleMessageAsync)
                .AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>((_, offsetStoreScope) => offsetStoreScope.StoreOffsetsAsync()),
            endpoint => endpoint.OnError(policy => policy.Retry(1).ThenSkip()));

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            await using DbConnection connection = await OpenConnectionAsync();
            await using DbTransaction transaction = await connection.BeginTransactionAsync();
            offsetStoreScope.EnlistTransaction(transaction);
            await offsetStoreScope.StoreOffsetsAsync();
            await transaction.CommitAsync();

            Received.Add(message.ContentEventOne!);
        }

        await ProduceAsync("0", "1");
        await AsyncTestingUtil.WaitAsync(() => Received.Count >= 2, Timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Received.ShouldBe(["0", "1"]);
        StoredOffsets.ShouldBe([1]);
    }

    // These stores don't join the ambient transaction
    [Theory]
    [InlineData(Memory)]
    [InlineData(Sqlite)]
    [InlineData(PostgreSql, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldStoreOffsets_WhenTransactionScopeIsCompletedButNotDisposed(string store)
    {
        await RunConsumerAsync(
            store,
            builder => builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleMessageAsync),
            connectionStringSuffix: ";Enlist=false");

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            using TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled);
            Received.Add(message.ContentEventOne!);
            transactionScope.Complete();
            await offsetStoreScope.StoreOffsetsAsync();
        }

        await ProduceAsync("0", "1");
        await WaitUntilStoredAsync(1);

        Received.ShouldBe(["0", "1"]);
        StoredOffsets.ShouldBe([1]);
    }

    [Theory]
    [InlineData(Sqlite, true)]
    [InlineData(Sqlite, false)]
    [InlineData(EntityFramework, true)]
    [InlineData(EntityFramework, false)]
    [InlineData(PostgreSql, true, Traits = ["Dependency", "Docker"])]
    [InlineData(PostgreSql, false, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldStoreOffsetsOutsideTransaction_WhenEndedWithoutStoringThem(string store, bool isCommitted)
    {
        List<DbTransaction> undisposedTransactions = [];

        await RunConsumerAsync(store, builder => builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            DbConnection connection = await OpenConnectionAsync();
            DbTransaction transaction = await connection.BeginTransactionAsync();
            offsetStoreScope.EnlistTransaction(transaction);
            undisposedTransactions.Add(transaction);

            if (isCommitted)
                await transaction.CommitAsync();
            else
                await transaction.RollbackAsync();

            Received.Add(message.ContentEventOne!);
        }

        await ProduceAsync("0", "1");
        await WaitUntilStoredAsync(1);
        await Consumer.Client.ReconnectAsync();
        await ProduceAsync("2");
        await WaitUntilStoredAsync(2);

        Received.ShouldBe(["0", "1", "2"]);
        undisposedTransactions.ForEach(transaction => transaction.Dispose());
    }

    // The last message received by the subscriber isn't processed yet when it stores the offsets, and its transaction ends before
    [Theory]
    [InlineData(Sqlite, false)]
    [InlineData(Sqlite, true)]
    [InlineData(EntityFramework, false)]
    [InlineData(EntityFramework, true)]
    [InlineData(PostgreSql, false, Traits = ["Dependency", "Docker"])]
    [InlineData(PostgreSql, true, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldLeaveOffsetsToNextMessage_WhenSubscriberLeavesSequenceEarlyAfterItsTransaction(
        string store,
        bool isBatch)
    {
        TestingCollection<long> offsetsStoredBySubscriber = [];

        await RunConsumerAsync(
            store,
            builder =>
            {
                if (!isBatch)
                    builder.AddTransientSequenceReader<TripletSequenceReader>();

                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, KafkaOffsetStoreScope>(HandleSequenceAsync);
            },
            endpoint =>
            {
                if (isBatch)
                    endpoint.EnableBatchProcessing(3);
            });

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages, KafkaOffsetStoreScope offsetStoreScope)
        {
            List<string> contents = [];

            await foreach (TestEventOne message in messages)
            {
                contents.Add(message.ContentEventOne!);

                if (contents.Count == 2)
                    break;
            }

            await using DbConnection connection = await OpenConnectionAsync();
            await using DbTransaction transaction = await connection.BeginTransactionAsync();
            offsetStoreScope.EnlistTransaction(transaction);
            await offsetStoreScope.StoreOffsetsAsync();
            await transaction.CommitAsync();

            offsetsStoredBySubscriber.Add(StoredOffsets[0]);
            Received.Add(string.Join("+", contents));
        }

        await ProduceAsync("0", "1", "2", "3", "4", "5");
        await AsyncTestingUtil.WaitAsync(() => Received.Count == 3, Timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        // The next sequence starts from the first message that wasn't received
        Received.ShouldBe(["0+1", "2+3", "4+5"]);
        offsetsStoredBySubscriber.ShouldBe([0, 2, 4]);
        StoredOffsets.ShouldBe([4]);
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Dependency", "Docker")]
    public async Task OffsetStore_ShouldNotWaitForRow_WhenSubscriberOfPendingSequenceLocksIt(bool isOtherPartition)
    {
        TaskCompletionSource sequenceStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunConsumerAsync(
            PostgreSql,
            builder => builder
                .AddTransientSequenceReader<TestEventOneSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, KafkaOffsetStoreScope>(HandleSequenceAsync)
                .AddDelegateSubscriber<TestEventTwo>(message => Received.Add(message.ContentEventTwo!)),
            configureConsumer: consumer => consumer.ProcessAllPartitionsTogether(),
            partitionsCount: 2);

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages, KafkaOffsetStoreScope offsetStoreScope)
        {
            await using DbConnection connection = await OpenConnectionAsync();
            await using DbTransaction transaction = await connection.BeginTransactionAsync();
            offsetStoreScope.EnlistTransaction(transaction);

            await using (DbCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT * FROM \"SilverbackKafkaOffsets\" WHERE \"Partition\" = 0 FOR UPDATE";
                await command.ExecuteNonQueryAsync();
            }

            await foreach (TestEventOne message in messages)
            {
                Received.Add(message.ContentEventOne!);
                await offsetStoreScope.StoreOffsetsAsync();
                sequenceStarted.TrySetResult();
            }

            await offsetStoreScope.StoreOffsetsAsync();
            await transaction.CommitAsync();
        }

        // Unlike the other messages, a chunked one doesn't break the sequence
        IProducer plainProducer = GetProducerForPartition(isOtherPartition ? 1 : 0, 10);
        await GetProducerForPartition(0, 10).ProduceAsync(new TestEventTwo { ContentEventTwo = "first" });
        await WaitUntilStoredAsync(2);

        await ProduceAsync("0", "1");
        await sequenceStarted.Task.WaitAsync(Timeout);
        await plainProducer.ProduceAsync(new TestEventTwo { ContentEventTwo = "A" });
        await plainProducer.ProduceAsync(new TestEventTwo { ContentEventTwo = "B" });

        // The second one is received only if the store of the first one completed, while the sequence is pending
        await AsyncTestingUtil.WaitAsync(() => Received.Contains("B"), Timeout);
        Received.ShouldContain("B");
        StoredOffsets[0].ShouldBe(2);

        await ProduceAsync("2");
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Received.ShouldContain("2");
        StoredOffsets[0].ShouldBeGreaterThan(2);
    }

    // Each message needs a single connection
    [Fact]
    [Trait("Dependency", "Docker")]
    public async Task OffsetStore_ShouldNotExhaustConnectionPool_WhenTransactionsOfManyPartitionsAreLeftOpen()
    {
        using Barrier barrier = new(2);

        await RunConsumerAsync(
            PostgreSql,
            builder =>
            {
                builder.Services.AddScoped<UnitOfWork>();
                builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope, UnitOfWork>(HandleMessageAsync);
            },
            partitionsCount: 2,
            connectionStringSuffix: ";Maximum Pool Size=2;Timeout=5");

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope, UnitOfWork unitOfWork)
        {
            await unitOfWork.BeginAsync(await OpenConnectionAsync(), offsetStoreScope, true);
            await Task.Run(() => barrier.SignalAndWait(Timeout));
            Received.Add(message.ContentEventOne!);
        }

        for (int i = 0; i < 3; i++)
        {
            await GetProducerForPartition(0).ProduceAsync(new TestEventOne { ContentEventOne = $"0-{i}" });
            await GetProducerForPartition(1).ProduceAsync(new TestEventOne { ContentEventOne = $"1-{i}" });
        }

        await AsyncTestingUtil.WaitAsync(() => Received.Count == 6, Timeout);
        await WaitUntilStoredAsync(2, 2);

        Received.Count.ShouldBe(6);
        StoredOffsets.ShouldBe([2, 2]);
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    private sealed class UnitOfWork : IDisposable
    {
        private DbConnection? _connection;

        private DbTransaction? _transaction;

        private bool _mustCommit;

        public async Task BeginAsync(DbConnection connection, KafkaOffsetStoreScope offsetStoreScope, bool mustCommit)
        {
            _connection = connection;
            _transaction = await connection.BeginTransactionAsync();
            _mustCommit = mustCommit;
            offsetStoreScope.EnlistTransaction(_transaction);
        }

        public void Dispose()
        {
            if (_mustCommit)
                _transaction?.Commit();

            _transaction?.Dispose();
            _connection?.Dispose();
        }
    }
}
