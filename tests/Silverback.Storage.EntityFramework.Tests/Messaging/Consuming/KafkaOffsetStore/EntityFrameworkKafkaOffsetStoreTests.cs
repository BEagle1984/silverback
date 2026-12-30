// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Storage;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Storage.EntityFramework.Messaging.Consuming.KafkaOffsetStore;

public sealed class EntityFrameworkKafkaOffsetStoreTests : IDisposable
{
    private readonly SqliteConnection _sqliteConnection;

    private readonly EntityFrameworkKafkaOffsetStoreSettings _offsetStoreSettings;

    private readonly SaveInterceptor _saveInterceptor = new();

    private readonly QueryInterceptor _queryInterceptor = new();

    private bool _isTrackingDisabled;

    private bool _areCommandsBatched;

    private Action? _beforeAcceptingChanges;

    public EntityFrameworkKafkaOffsetStoreTests()
    {
        _sqliteConnection = new SqliteConnection($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        _sqliteConnection.Open();

        _offsetStoreSettings = new EntityFrameworkKafkaOffsetStoreSettings(
            typeof(TestDbContext),
            (serviceProvider, _) => serviceProvider.GetRequiredService<TestDbContext>());
    }

    [Fact]
    public async Task GetStoredOffsets_ShouldReturnStoredOffsetsForGroup()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddDbContext<TestDbContext>(options => options.UseSqlite(_sqliteConnection))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddEntityFrameworkKafkaOffsetStore()));

        using IServiceScope scope = serviceProvider.CreateScope();
        TestDbContext dbContext = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await dbContext.Database.EnsureCreatedAsync();

        IKafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<IKafkaOffsetStoreFactory>();
        EntityFrameworkKafkaOffsetStore store = (EntityFrameworkKafkaOffsetStore)factory.GetStore(_offsetStoreSettings, serviceProvider);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 42), false)
            ]);
        await store.StoreOffsetsAsync(
            "group2",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)
            ]);

        IReadOnlyCollection<KafkaOffset> offsets = store.GetStoredOffsets("group1");

        offsets.Count.ShouldBe(2);
        offsets.ShouldBe(
            [
                new KafkaOffset("topic1", 0, 42),
                new KafkaOffset("topic1", 1, 42)
            ],
            true);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldStoreOffsets()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddDbContext<TestDbContext>(options => options.UseSqlite(_sqliteConnection))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddEntityFrameworkKafkaOffsetStore()));

        using IServiceScope scope = serviceProvider.CreateScope();
        TestDbContext dbContext = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await dbContext.Database.EnsureCreatedAsync();

        IKafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<IKafkaOffsetStoreFactory>();
        IKafkaOffsetStore store = factory.GetStore(_offsetStoreSettings, serviceProvider);

        KafkaOffset[] offsets =
        [
            new("topic1", 3, 42),
            new("topic1", 5, 42)
        ];

        await store.StoreOffsetsAsync("group1", [.. offsets.Select(offset => new KafkaOffsetUpdate(offset, false))]);

        IReadOnlyCollection<KafkaOffset> storedOffsets = store.GetStoredOffsets("group1");
        storedOffsets.Count.ShouldBe(2);
        storedOffsets.ShouldBe(offsets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOffsetsAsync_ShouldReplaceLowerOffset(bool replace)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 43), replace)]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 43)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldKeepGreaterOffset_WhenNotReplacing()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 41), false)]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 42)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldReplaceGreaterOffset_WhenReplacing()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), true)]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 10)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldReplaceGreaterOffsetsOfReplacingPartitionsOnly()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 42), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 0, 42), false)
            ]);
        await store.StoreOffsetsAsync("group2", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 42), false)]);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 11), true),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 2, 12), true),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 0, 50), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 1, 13), false)
            ]);

        store.GetStoredOffsets("group1").ShouldBe(
            [
                new KafkaOffset("topic1", 0, 42),
                new KafkaOffset("topic1", 1, 11),
                new KafkaOffset("topic1", 2, 12),
                new KafkaOffset("topic2", 0, 50),
                new KafkaOffset("topic2", 1, 13)
            ],
            true);
        store.GetStoredOffsets("group2").ShouldBe([new KafkaOffset("topic1", 1, 42)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOffsetsAsync_ShouldSucceed_WhenSameOffsetIsStoredAgain(bool replace)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        KafkaOffsetUpdate[] updates =
        [
            new(new KafkaOffset("topic1", 0, 42), replace),
            new(new KafkaOffset("topic1", 1, 42), replace)
        ];
        await store.StoreOffsetsAsync("group1", updates);

        await store.StoreOffsetsAsync("group1", updates);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 42), new KafkaOffset("topic1", 1, 42)], true);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldStoreOffsetsGreaterThanInt32()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 2_147_483_648), false)]);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 5_000_000_000), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, long.MaxValue), true)
            ]);

        store.GetStoredOffsets("group1").ShouldBe(
            [
                new KafkaOffset("topic1", 0, 5_000_000_000),
                new KafkaOffset("topic1", 1, long.MaxValue)
            ],
            true);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldKeepGreatestOffset_WhenStoringConcurrently()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();

        await Task.WhenAll(
            Enumerable.Range(1, 5).Select(offset => Task.Run(() => store.StoreOffsetsAsync(
                "group1",
                [
                    new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, offset), false),
                    new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 100 - offset), false)
                ]))));

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 5), new KafkaOffset("topic1", 1, 99)], true);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldStoreNothing_WhenAnyOffsetFails()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);
        await RefusePartition13Async();

        await Should.ThrowAsync<DbUpdateException>(() => store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 43), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 43), true),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 13, 43), false)
            ]));

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 42)]);
    }

    // With such a batch, used e.g. for SQL Server, EF Core reports the first inserted row as the failed one, whichever was refused
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task StoreOffsetsAsync_ShouldRepeatStore_WhenOffsetIsInsertedMeanwhileAndCommandsAreBatched(int insertedPartition)
    {
        _areCommandsBatched = true;
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false)]);
        _saveInterceptor.BeforeNextSave(() => InsertOffsetAsync(insertedPartition, 15));

        await store.StoreOffsetsAsync(
            "group1",
            [.. Enumerable.Range(0, 4).Select(partition => new KafkaOffsetUpdate(new KafkaOffset("topic1", partition, 20), false))]);

        store.GetStoredOffsets("group1").ShouldBe(
            Enumerable.Range(0, 4).Select(partition => new KafkaOffset("topic1", partition, 20)),
            true);
    }

    // The offsets are still tracked as unsaved, but the failure isn't theirs
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOffsetsAsync_ShouldRethrow_WhenAnotherDbContextFailsBeforeChangesAreAccepted(bool isConcurrencyException)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await using TestDbContext otherDbContext = CreateDbContext(null);
        otherDbContext.Add(new SilverbackStoredOffset { GroupId = "group1", Topic = "topic1", Partition = 0, Offset = 20 });
        DbUpdateException exception = CreateException(isConcurrencyException, otherDbContext);
        _beforeAcceptingChanges = () => throw exception;

        DbUpdateException thrownException = await Should.ThrowAsync<DbUpdateException>(() => store.StoreOffsetsAsync(
            "group1",
            [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), false)]));

        thrownException.ShouldBeSameAs(exception);
        _saveInterceptor.SavesCount.ShouldBe(1);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldNotRepeatStore_WhenUpdateFails()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);
        await ExecuteNonQueryAsync("CREATE TRIGGER refuse BEFORE UPDATE ON Offsets BEGIN SELECT RAISE(ABORT, 'Refused.'); END");

        await Should.ThrowAsync<DbUpdateException>(() =>
            store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 43), false)]));

        _saveInterceptor.SavesCount.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoreOffsetsAsync_ShouldJoinEnlistedTransaction(bool commit)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);
        KafkaOffsetUpdate[] updates =
        [
            new(new KafkaOffset("topic1", 0, 10), true),
            new(new KafkaOffset("topic1", 1, 11), false)
        ];
        SilverbackContext context = new(new ServiceCollection().BuildServiceProvider());

        await using (DbTransaction transaction = await _sqliteConnection.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);

            await store.StoreOffsetsAsync("group1", updates, context);
            await store.StoreOffsetsAsync("group1", updates, context);
            await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 5), false)], context);

            if (commit)
                await storageTransaction.CommitAsync();
            else
                await storageTransaction.RollbackAsync();
        }

        store.GetStoredOffsets("group1").ShouldBe(
            commit ? [new KafkaOffset("topic1", 0, 10), new KafkaOffset("topic1", 1, 11)] : [new KafkaOffset("topic1", 0, 42)],
            true);
    }

    [Theory]
    [InlineData(30, false, 30)]
    [InlineData(15, false, 20)]
    [InlineData(30, true, 20)]
    [InlineData(null, false, 20)]
    public async Task StoreOffsetsAsync_ShouldRepeatStore_WhenOffsetIsChangedMeanwhile(int? changedOffset, bool replace, int expectedOffset)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false)]);
        _saveInterceptor.BeforeNextSave(() => ExecuteNonQueryAsync(
            changedOffset.HasValue ? $"UPDATE Offsets SET Offset = {changedOffset}" : "DELETE FROM Offsets"));

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), replace),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 20), false)
            ]);

        store.GetStoredOffsets("group1").ShouldBe(
            [
                new KafkaOffset("topic1", 0, expectedOffset),
                new KafkaOffset("topic1", 1, 20)
            ],
            true);
    }

    [Theory]
    [InlineData(30, false, 30)]
    [InlineData(15, false, 20)]
    [InlineData(30, true, 20)]
    public async Task StoreOffsetsAsync_ShouldRepeatStore_WhenOffsetIsInsertedMeanwhile(int insertedOffset, bool replace, int expectedOffset)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        _saveInterceptor.BeforeNextSave(() => InsertOffsetAsync(0, insertedOffset));

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), replace),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 20), false)
            ]);

        store.GetStoredOffsets("group1").ShouldBe(
            [
                new KafkaOffset("topic1", 0, expectedOffset),
                new KafkaOffset("topic1", 1, 20)
            ],
            true);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback is invoked before the transaction is disposed")]
    public async Task StoreOffsetsAsync_ShouldRepeatStoreInEnlistedTransaction_WhenOffsetIsInsertedMeanwhile()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        SilverbackContext context = new(new ServiceCollection().BuildServiceProvider());

        await using (DbTransaction transaction = await _sqliteConnection.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);
            _saveInterceptor.BeforeNextSave(() => InsertOffsetAsync(0, 15, (SqliteTransaction)transaction));

            await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), false)], context);
            await storageTransaction.CommitAsync();
        }

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 20)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldThrow_WhenOffsetKeepsChanging()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false)]);
        _saveInterceptor.BeforeEachSave(() => ExecuteNonQueryAsync("UPDATE Offsets SET Offset = Offset + 1"));

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => store.StoreOffsetsAsync(
            "group1",
            [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 1000), false)]));
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldNotRepeatStore_WhenFailureIsNotCausedByAnotherStore()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await RefusePartition13Async();

        await Should.ThrowAsync<DbUpdateException>(() => store.StoreOffsetsAsync(
            "group1",
            [new KafkaOffsetUpdate(new KafkaOffset("topic1", 13, 42), false)]));

        _saveInterceptor.SavesCount.ShouldBe(1);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldRepeatStoreInAmbientTransaction_WhenOffsetIsChangedMeanwhile()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false)]);
        _saveInterceptor.BeforeNextSave(() => ExecuteNonQueryAsync("UPDATE Offsets SET Offset = 15"));

        using (TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), false)]);
            transactionScope.Complete();
        }

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 20)]);
    }

    // A failed statement can doom the ambient transaction, and the next ones would hide the original error
    [Fact]
    public async Task StoreOffsetsAsync_ShouldNotRepeatStoreInAmbientTransaction_WhenOffsetIsInsertedMeanwhile()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        _saveInterceptor.BeforeNextSave(() => InsertOffsetAsync(0, 15));

        using TransactionScope transactionScope = new(TransactionScopeAsyncFlowOption.Enabled);

        await Should.ThrowAsync<DbUpdateException>(() => store.StoreOffsetsAsync(
            "group1",
            [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), false)]));
        _saveInterceptor.SavesCount.ShouldBe(1);
    }

    // E.g. an interceptor that audits the changes: the offset was stored, and the failure isn't a conflict to be solved
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOffsetsAsync_ShouldRethrow_WhenInterceptorFailsAfterSaving(bool isConcurrencyException)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        DbUpdateException? exception = null;
        _saveInterceptor.AfterNextSave(dbContext =>
        {
            dbContext.Add(new AuditEntry());
            exception = CreateException(isConcurrencyException, dbContext);
            throw exception;
        });

        DbUpdateException thrownException = await Should.ThrowAsync<DbUpdateException>(() => store.StoreOffsetsAsync(
            "group1",
            [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), false)]));

        thrownException.ShouldBeSameAs(exception);
        _saveInterceptor.SavesCount.ShouldBe(1);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldReplaceLowerOffset_WhenDbContextDoesNotTrackQueries()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        _isTrackingDisabled = true;

        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false)]);
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), false)]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 20)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOffsetsAsync_ShouldApplyEveryUpdate_WhenPartitionIsRepeated(bool isStoredAlready)
    {
        IKafkaOffsetStore store = await CreateStoreAsync();

        if (isStoredAlready)
            await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false)]);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 20), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 21), false)
            ]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 21)]);
    }

    // The offsets of the other partitions can be locked by the transactions of other subscribers
    [Fact]
    public async Task StoreOffsetsAsync_ShouldReadOnlyOffsetsBeingStored()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 0, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 1, 10), false)
            ]);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 11), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 1, 11), false)
            ]);

        _saveInterceptor.LastTrackedOffsets.Select(storedOffset => (storedOffset.Topic, storedOffset.Partition))
            .ShouldBe([("topic1", 0), ("topic2", 1)], true);
    }

    // Kafka distinguishes the case of the topics. Sharing the row, the offset of one of them would silently skip messages of the other.
    [Fact]
    public async Task StoreOffsetsAsync_ShouldThrow_WhenDatabaseIgnoresCaseOfTopics()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await ExecuteNonQueryAsync("DROP TABLE Offsets");
        await ExecuteNonQueryAsync(
            "CREATE TABLE Offsets (GroupId TEXT, Topic TEXT COLLATE NOCASE, Partition INTEGER, Offset INTEGER, " +
            "PRIMARY KEY (GroupId, Topic, Partition))");
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false)]);

        await Should.ThrowAsync<DbUpdateException>(() =>
            store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("Topic1", 0, 20), false)]));

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 10)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldReadOffsetsOfSameTopicTogether()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 0, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 2, 10), false)
            ]);

        _queryInterceptor.QueriesCount.ShouldBe(2);
        store.GetStoredOffsets("group1").Count.ShouldBe(4);
    }

    public void Dispose() => _sqliteConnection.Dispose();

    [SuppressMessage("Usage", "EF1001:Internal EF Core API usage", Justification = "Needed to create a DbUpdateConcurrencyException")]
    private static DbUpdateException CreateException(bool isConcurrencyException, DbContext dbContext)
    {
        IUpdateEntry[] entries = [.. dbContext.ChangeTracker.Entries().Select(entry => (IUpdateEntry)entry.GetInfrastructure())];

        return isConcurrencyException
            ? new DbUpdateConcurrencyException("audit", null, entries)
            : new DbUpdateException("audit", null, entries);
    }

    private async Task<EntityFrameworkKafkaOffsetStore> CreateStoreAsync()
    {
        IServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();

        await using TestDbContext dbContext = CreateDbContext(null);
        await dbContext.Database.EnsureCreatedAsync();

        return new EntityFrameworkKafkaOffsetStore(
            new EntityFrameworkKafkaOffsetStoreSettings(typeof(TestDbContext), (_, context) => CreateDbContext(context)),
            serviceProvider.GetRequiredService<IServiceScopeFactory>());
    }

    private TestDbContext CreateDbContext(ISilverbackContext? context)
    {
        DbContextOptionsBuilder<TestDbContext> optionsBuilder = new();

        if (context.GetActiveDbTransaction<DbTransaction>() is { Connection: { } connection })
            optionsBuilder.UseSqlite(connection);
        else
            optionsBuilder.UseSqlite(_sqliteConnection.ConnectionString);

        optionsBuilder
            .AddInterceptors(_saveInterceptor, _queryInterceptor)
            .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.AmbientTransactionWarning));

        if (_areCommandsBatched)
            optionsBuilder.ReplaceService<IModificationCommandBatchFactory, MultipleCommandsBatchFactory>();

        if (_isTrackingDisabled)
            optionsBuilder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);

        return new TestDbContext(optionsBuilder.Options) { BeforeAcceptingChanges = _beforeAcceptingChanges };
    }

    private Task RefusePartition13Async() =>
        ExecuteNonQueryAsync("CREATE TRIGGER refuse BEFORE INSERT ON Offsets WHEN NEW.Partition = 13 BEGIN SELECT RAISE(ABORT, 'Refused.'); END");

    private Task InsertOffsetAsync(int partition, long offset, SqliteTransaction? transaction = null) =>
        ExecuteNonQueryAsync(
            $"INSERT INTO Offsets (GroupId, Topic, Partition, Offset) VALUES ('group1', 'topic1', {partition}, {offset})",
            transaction);

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test code")]
    private async Task ExecuteNonQueryAsync(string sql, SqliteTransaction? transaction = null)
    {
        await using SqliteCommand command = _sqliteConnection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class SaveInterceptor : SaveChangesInterceptor
    {
        private Func<Task>? _beforeNextSave;

        private Func<Task>? _beforeEachSave;

        private Action<DbContext>? _afterNextSave;

        public int SavesCount { get; private set; }

        public IReadOnlyCollection<SilverbackStoredOffset> LastTrackedOffsets { get; private set; } = [];

        public void BeforeNextSave(Func<Task> action) => _beforeNextSave = action;

        public void BeforeEachSave(Func<Task> action) => _beforeEachSave = action;

        public void AfterNextSave(Action<DbContext> action) => _afterNextSave = action;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            SavesCount++;
            LastTrackedOffsets = [.. eventData.Context!.ChangeTracker.Entries<SilverbackStoredOffset>().Select(entry => entry.Entity)];

            Func<Task>? action = _beforeNextSave ?? _beforeEachSave;
            _beforeNextSave = null;

            if (action != null)
                await action.Invoke();

            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            Action<DbContext>? action = _afterNextSave;
            _afterNextSave = null;
            action?.Invoke(eventData.Context!);

            return ValueTask.FromResult(result);
        }
    }

    private sealed class QueryInterceptor : DbCommandInterceptor
    {
        public int QueriesCount { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.CommandSource == CommandSource.LinqQuery)
                QueriesCount++;

            return ValueTask.FromResult(result);
        }
    }

    private sealed class MultipleCommandsBatchFactory : IModificationCommandBatchFactory
    {
        private readonly ModificationCommandBatchFactoryDependencies _dependencies;

        public MultipleCommandsBatchFactory(ModificationCommandBatchFactoryDependencies dependencies)
        {
            _dependencies = dependencies;
        }

        public ModificationCommandBatch Create() => new MultipleCommandsBatch(_dependencies);
    }

    private sealed class MultipleCommandsBatch : AffectedCountModificationCommandBatch
    {
        public MultipleCommandsBatch(ModificationCommandBatchFactoryDependencies dependencies)
            : base(dependencies, 42)
        {
        }
    }

    private sealed class AuditEntry
    {
        public int Id { get; set; }
    }

    private class TestDbContext : DbContext
    {
        public TestDbContext(DbContextOptions<TestDbContext> options)
            : base(options)
        {
        }

        public Action? BeforeAcceptingChanges { get; init; }

        public DbSet<SilverbackStoredOffset> Offsets { get; set; } = null!;

        public DbSet<AuditEntry> AuditEntries { get; set; } = null!;

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            int result = await base.SaveChangesAsync(acceptAllChangesOnSuccess && BeforeAcceptingChanges == null, cancellationToken);

            if (BeforeAcceptingChanges != null)
            {
                BeforeAcceptingChanges.Invoke();
                ChangeTracker.AcceptAllChanges();
            }

            return result;
        }
    }
}
