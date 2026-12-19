// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Storage;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Storage.Sqlite.Messaging.Producing.TransactionalOutbox;

public sealed class SqliteOutboxWriterTests : IDisposable
{
    private readonly SqliteOutboxSettings _outboxSettings;

    private readonly SqliteConnection _sqliteConnection;

    private readonly SqliteOutboxReader _outboxReader;

    public SqliteOutboxWriterTests()
    {
        _outboxSettings = new SqliteOutboxSettings($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        _sqliteConnection = new SqliteConnection(_outboxSettings.ConnectionString);
        _sqliteConnection.Open();

        _outboxReader = new SqliteOutboxReader(_outboxSettings, TimeProvider.System);
    }

    [Fact]
    public async Task AddAsync_ShouldAddItemToStorage()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        OutboxMessage outboxMessage1 = new([0x01], null, "test");
        OutboxMessage outboxMessage2 = new([0x02], null, "test");
        OutboxMessage outboxMessage3 = new([0x03], null, "test");
        await outboxWriter.AddAsync(outboxMessage1);
        await outboxWriter.AddAsync(outboxMessage2);
        await outboxWriter.AddAsync(outboxMessage3);

        List<OutboxMessage> dbOutboxMessages = await (await _outboxReader.GetAsync(10)).ToListAsync();
        dbOutboxMessages.Count.ShouldBe(3);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage1.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage1.EndpointName);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage2.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage2.EndpointName);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage3.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage3.EndpointName);
    }

    [Fact]
    public async Task AddAsync_ShouldAddItemsToStorage()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        OutboxMessage outboxMessage1 = new([0x01], null, "test");
        OutboxMessage outboxMessage2 = new([0x02], null, "test");
        OutboxMessage outboxMessage3 = new([0x03], null, "test");
        await outboxWriter.AddAsync([outboxMessage1, outboxMessage2, outboxMessage3]);

        List<OutboxMessage> dbOutboxMessages = await (await _outboxReader.GetAsync(10)).ToListAsync();
        dbOutboxMessages.Count.ShouldBe(3);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage1.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage1.EndpointName);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage2.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage2.EndpointName);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage3.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage3.EndpointName);
    }

    [Fact]
    public async Task AddAsync_ShouldAddAsyncItemsToStorage()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        OutboxMessage outboxMessage1 = new([0x01], null, "test");
        OutboxMessage outboxMessage2 = new([0x02], null, "test");
        OutboxMessage outboxMessage3 = new([0x03], null, "test");
        await outboxWriter.AddAsync(new[] { outboxMessage1, outboxMessage2, outboxMessage3 }.ToAsyncEnumerable());

        List<OutboxMessage> dbOutboxMessages = await (await _outboxReader.GetAsync(10)).ToListAsync();
        dbOutboxMessages.Count.ShouldBe(3);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage1.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage1.EndpointName);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage2.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage2.EndpointName);
        dbOutboxMessages.ShouldContain(dbOutboxMessage => dbOutboxMessage.Content!.SequenceEqual(outboxMessage3.Content!) &&
                                                          dbOutboxMessage.Headers == null &&
                                                          dbOutboxMessage.EndpointName == outboxMessage3.EndpointName);
    }

    [Fact]
    public async Task AddAsync_ShouldAddItemsWithNullContentToStorage()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        await outboxWriter.AddAsync(new OutboxMessage(null, null, "test1"));
        await outboxWriter.AddAsync([new OutboxMessage(null, null, "test2")]);
        await outboxWriter.AddAsync(new[] { new OutboxMessage(null, null, "test3") }.ToAsyncEnumerable());

        List<OutboxMessage> dbOutboxMessages = await (await _outboxReader.GetAsync(10)).ToListAsync();
        dbOutboxMessages.Count.ShouldBe(3);
        dbOutboxMessages.ShouldAllBe(dbOutboxMessage => dbOutboxMessage.Content == null);
        dbOutboxMessages.Select(dbOutboxMessage => dbOutboxMessage.EndpointName).ShouldBe(["test1", "test2", "test3"], ignoreOrder: true);
    }

    [Fact]
    public async Task AddAsync_ShouldAddItemsWithHeadersToStorage()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        await outboxWriter.AddAsync(new OutboxMessage([0x01], [new MessageHeader("one", "1")], "test1"));
        await outboxWriter.AddAsync([new OutboxMessage([0x02], [new MessageHeader("two", "2")], "test2")]);
        await outboxWriter.AddAsync(new[] { new OutboxMessage([0x03], [new MessageHeader("three", "3")], "test3") }.ToAsyncEnumerable());

        List<OutboxMessage> dbOutboxMessages = await (await _outboxReader.GetAsync(10)).ToListAsync();
        dbOutboxMessages.Count.ShouldBe(3);
        dbOutboxMessages.Single(dbOutboxMessage => dbOutboxMessage.EndpointName == "test1").Headers.ShouldBe([new MessageHeader("one", "1")]);
        dbOutboxMessages.Single(dbOutboxMessage => dbOutboxMessage.EndpointName == "test2").Headers.ShouldBe([new MessageHeader("two", "2")]);
        dbOutboxMessages.Single(dbOutboxMessage => dbOutboxMessage.EndpointName == "test3").Headers.ShouldBe([new MessageHeader("three", "3")]);
    }

    [Fact]
    public async Task AddAsync_ShouldSetCreationTimestampAccordingToTimeProvider()
    {
        // In the future, for any message created according to the system clock to be the oldest one
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriter outboxWriter = serviceProvider.GetRequiredService<IOutboxWriterFactory>().GetWriter(_outboxSettings, serviceProvider);
        IOutboxReader outboxReader = serviceProvider.GetRequiredService<IOutboxReaderFactory>().GetReader(_outboxSettings, serviceProvider);

        OutboxMessage[] outboxMessages = [new([0x01], null, "test"), new([0x02], null, "test")];
        await outboxWriter.AddAsync(outboxMessages[0]);
        await outboxWriter.AddAsync(outboxMessages);
        await outboxWriter.AddAsync(outboxMessages.ToAsyncEnumerable());

        timeProvider.Advance(TimeSpan.FromMinutes(10));

        (await outboxReader.GetMaxAgeAsync()).ShouldBe(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task AddAsync_ShouldEnlistInTransaction()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        await outboxWriter.AddAsync(new OutboxMessage([0x01], null, "test"));
        await outboxWriter.AddAsync(new OutboxMessage([0x02], null, "test"));
        await outboxWriter.AddAsync(new OutboxMessage([0x03], null, "test"));

        SqliteConnection connection = new(_outboxSettings.ConnectionString);
        await connection.OpenAsync();

        SilverbackContext context = new(serviceProvider);

        await using (DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);

            // Add and rollback
            await outboxWriter.AddAsync(new OutboxMessage([0x99], null, "test"), context);
            await transaction.RollbackAsync();
        }

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(3);

        // Add after rollback
        await outboxWriter.AddAsync(
            new OutboxMessage([0x99], null, "test"),
            context);

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(4);

        // Begin new transaction, add and commit
        await using (DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);

            await outboxWriter.AddAsync(new OutboxMessage([0x99], null, "test"), context);
            await outboxWriter.AddAsync(new OutboxMessage([0x99], null, "test"), context);
            await outboxWriter.AddAsync(new OutboxMessage([0x99], null, "test"), context);
            await transaction.CommitAsync();
        }

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(7);
    }

    [Fact]
    public async Task AddAsync_ShouldEnlistInTransaction_WhenStoringBatch()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        await outboxWriter.AddAsync(new OutboxMessage([0x01], null, "test"));
        await outboxWriter.AddAsync(new OutboxMessage([0x02], null, "test"));
        await outboxWriter.AddAsync(new OutboxMessage([0x03], null, "test"));

        SqliteConnection connection = new(_outboxSettings.ConnectionString);
        await connection.OpenAsync();

        SilverbackContext context = new(serviceProvider);

        await using (DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);

            // Add and rollback
            await outboxWriter.AddAsync(
                [
                    new OutboxMessage([0x99], null, "test"),
                    new OutboxMessage([0x99], null, "test")
                ],
                context);
            await transaction.RollbackAsync();
        }

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(3);

        // Add after rollback
        await outboxWriter.AddAsync(
            new OutboxMessage([0x99], null, "test"),
            context);

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(4);

        // Begin new transaction, add and commit
        await using (DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);

            await outboxWriter.AddAsync(
                [
                    new OutboxMessage([0x99], null, "test"),
                    new OutboxMessage([0x99], null, "test"),
                    new OutboxMessage([0x99], null, "test")
                ],
                context);
            await transaction.CommitAsync();
        }

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(7);
    }

    [Fact]
    public async Task AddAsync_ShouldEnlistInTransaction_WhenStoringAsyncBatch()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddSqliteOutbox()));

        SilverbackStorageInitializer storageInitializer = serviceProvider.GetRequiredService<SilverbackStorageInitializer>();
        await storageInitializer.CreateSqliteOutboxAsync(_outboxSettings);

        IOutboxWriterFactory writerFactory = serviceProvider.GetRequiredService<IOutboxWriterFactory>();
        IOutboxWriter outboxWriter = writerFactory.GetWriter(_outboxSettings, serviceProvider);

        await outboxWriter.AddAsync(new OutboxMessage([0x01], null, "test"));
        await outboxWriter.AddAsync(new OutboxMessage([0x02], null, "test"));
        await outboxWriter.AddAsync(new OutboxMessage([0x03], null, "test"));

        SqliteConnection connection = new(_outboxSettings.ConnectionString);
        await connection.OpenAsync();

        SilverbackContext context = new(serviceProvider);

        await using (DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);

            // Add and rollback
            await outboxWriter.AddAsync(
                new OutboxMessage[]
                {
                    new([0x99], null, "test"),
                    new([0x99], null, "test")
                }.ToAsyncEnumerable(),
                context);
            await transaction.RollbackAsync();
        }

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(3);

        // Add after rollback
        await outboxWriter.AddAsync(
            new OutboxMessage([0x99], null, "test"),
            context);

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(4);

        // Begin new transaction, add and commit
        await using (DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadUncommitted))
        {
            await using IStorageTransaction storageTransaction = context.EnlistDbTransaction(transaction);

            await outboxWriter.AddAsync(
                new OutboxMessage[]
                {
                    new([0x99], null, "test"),
                    new([0x99], null, "test"),
                    new([0x99], null, "test")
                }.ToAsyncEnumerable(),
                context);
            await transaction.CommitAsync();
        }

        (await (await _outboxReader.GetAsync(10)).ToListAsync()).Count.ShouldBe(7);
    }

    public void Dispose() => _sqliteConnection.Dispose();
}
