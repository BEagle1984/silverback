// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Storage;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Storage.Sqlite.Messaging.Consuming.KafkaOffsetStore;

public sealed class SqliteKafkaOffsetStoreTests : IDisposable
{
    private readonly SqliteKafkaOffsetStoreSettings _offsetStoreSettings;

    private readonly SqliteConnection _sqliteConnection;

    public SqliteKafkaOffsetStoreTests()
    {
        _offsetStoreSettings = new SqliteKafkaOffsetStoreSettings($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        _sqliteConnection = new SqliteConnection(_offsetStoreSettings.ConnectionString);
        _sqliteConnection.Open();
    }

    [Fact]
    public async Task GetStoredOffsets_ShouldReturnStoredOffsetsForGroup()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddSqliteKafkaOffsetStore()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteKafkaOffsetStoreAsync(_offsetStoreSettings);

        IKafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<IKafkaOffsetStoreFactory>();
        SqliteKafkaOffsetStore store = (SqliteKafkaOffsetStore)factory.GetStore(_offsetStoreSettings, serviceProvider);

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
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddSqliteKafkaOffsetStore()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteKafkaOffsetStoreAsync(_offsetStoreSettings);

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
            Enumerable.Range(1, 20).Select(offset => Task.Run(() => store.StoreOffsetsAsync(
                "group1",
                [
                    new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, offset), false),
                    new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 100 - offset), false)
                ]))));

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 20), new KafkaOffset("topic1", 1, 99)], true);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldStoreNothing_WhenAnyOffsetFails()
    {
        IKafkaOffsetStore store = await CreateStoreAsync();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);
        await RefusePartition13Async();

        await Should.ThrowAsync<SqliteException>(() => store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 43), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 43), true),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 13, 43), false)
            ]));

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 42)]);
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

        await using SqliteConnection connection = new(_offsetStoreSettings.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using (DbTransaction transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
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

    public void Dispose() => _sqliteConnection.Dispose();

    private async Task<SqliteKafkaOffsetStore> CreateStoreAsync()
    {
        SilverbackStorageInitializer storageInitializer = new(new ServiceCollection().BuildServiceProvider());
        await storageInitializer.CreateSqliteKafkaOffsetStoreAsync(_offsetStoreSettings);

        return new SqliteKafkaOffsetStore(_offsetStoreSettings);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test code")]
    private async Task RefusePartition13Async()
    {
        await using SqliteCommand command = _sqliteConnection.CreateCommand();
        command.CommandText = $"CREATE TRIGGER refuse BEFORE INSERT ON {_offsetStoreSettings.TableName} WHEN NEW.Partition = 13 " +
                              "BEGIN SELECT RAISE(ABORT, 'Refused.'); END";
        await command.ExecuteNonQueryAsync();
    }
}
