// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Messages;
using Silverback.Storage;
using Silverback.Tests.Integration.E2E.TestHost.Database;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.TestHost;

/// <summary>
///     Runs the same scenario with every client side offset store.
/// </summary>
[Trait("Type", "E2E")] // Specified here because traits are not inherited from KafkaTests
[Trait("Broker", "Kafka")]
public abstract class OffsetStoreTestsBase : KafkaTests, IClassFixture<PostgresContainerFixture>
{
    protected const string Memory = "memory";

    protected const string Sqlite = "sqlite";

    protected const string EntityFramework = "entity framework";

    protected const string PostgreSql = "postgresql";

    protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly PostgresContainerFixture _postgresContainerFixture;

    private SqliteDatabase? _sqliteDatabase;

    private string _store = Memory;

    private string _connectionString = "";

    protected OffsetStoreTestsBase(ITestOutputHelper testOutputHelper, PostgresContainerFixture postgresContainerFixture)
        : base(testOutputHelper)
    {
        _postgresContainerFixture = postgresContainerFixture;
    }

    protected KafkaConsumer Consumer =>
        Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

    protected TestingCollection<string> Received { get; } = [];

    // The offset stored in each partition
    protected IReadOnlyList<long> StoredOffsets =>
    [
        .. Host.ServiceProvider.GetRequiredService<IKafkaOffsetStoreFactory>()
            .GetStore(Consumer.Configuration.ClientSideOffsetStore!, Host.ServiceProvider)
            .GetStoredOffsets(DefaultGroupId)
            .OrderBy(offset => offset.TopicPartition.Partition.Value)
            .Select(offset => offset.Offset.Value)
    ];

    protected async Task RunConsumerAsync(
        string store,
        Action<SilverbackBuilder> configure,
        Action<KafkaConsumerEndpointConfigurationBuilder<object>>? configureEndpoint = null,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        int partitionsCount = 1,
        string connectionStringSuffix = "")
    {
        _store = store;

        if (store == PostgreSql)
        {
            _connectionString = await _postgresContainerFixture.GetNewConnectionStringAsync() + connectionStringSuffix;
        }
        else if (store != Memory)
        {
            _sqliteDatabase = await SqliteDatabase.StartAsync();
            _connectionString = _sqliteDatabase.ConnectionString;
        }

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            InitDatabase(services);

            SilverbackBuilder builder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsCount))
                    .AddInMemoryKafkaOffsetStore()
                    .AddSqliteKafkaOffsetStore()
                    .AddEntityFrameworkKafkaOffsetStore()
                    .AddPostgreSqlKafkaOffsetStore())
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer =>
                    {
                        consumer
                            .WithGroupId(DefaultGroupId)
                            .DisableOffsetsCommit()
                            .AutoResetOffsetToEarliest()
                            .StoreOffsetsClientSide(UseStore)
                            .Consume(endpoint =>
                            {
                                endpoint.ConsumeFrom(DefaultTopicName);
                                configureEndpoint?.Invoke(endpoint);
                            });

                        configureConsumer?.Invoke(consumer);
                    }));

            configure.Invoke(builder);
        });
    }

    protected async Task ProduceAsync(params string[] contents)
    {
        foreach (string content in contents)
        {
            await GetProducerForPartition(0).ProduceAsync(new TestEventOne { ContentEventOne = content });
        }
    }

    protected IProducer GetProducerForPartition(int partition, int chunkSize = int.MaxValue) =>
        Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<IEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition).EnableChunking(chunkSize)));

    // The offsets of a partition without any aren't stored yet
    protected Task WaitUntilStoredAsync(params long[] offsets) => AsyncTestingUtil.WaitAsync(() => StoredOffsets.SequenceEqual(offsets), Timeout);

    protected async Task<DbConnection> OpenConnectionAsync()
    {
        DbConnection connection = _store == PostgreSql ? new NpgsqlConnection(_connectionString) : new SqliteConnection(_connectionString);
        await connection.OpenAsync();

        return connection;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing)
            _sqliteDatabase?.Dispose();
    }

    private void InitDatabase(IServiceCollection services)
    {
        switch (_store)
        {
            case Sqlite:
                services.InitDatabase(initializer => initializer.CreateSqliteKafkaOffsetStoreAsync(_connectionString));
                break;
            case EntityFramework:
                services.AddDbContextFactory<OffsetsDbContext>(options => options.UseSqlite(_connectionString)).InitDbContext<OffsetsDbContext>();
                break;
            case PostgreSql:
                services.InitDatabase(initializer => initializer.CreatePostgreSqlKafkaOffsetStoreAsync(_connectionString));
                break;
        }
    }

    private IKafkaOffsetStoreSettingsImplementationBuilder UseStore(KafkaOffsetStoreSettingsBuilder builder) =>
        _store switch
        {
            Sqlite => builder.UseSqlite(_connectionString),
            EntityFramework => builder.UseEntityFramework<OffsetsDbContext>(),
            PostgreSql => builder.UsePostgreSql(_connectionString),
            _ => builder.UseMemory()
        };

    private sealed class OffsetsDbContext : DbContext
    {
        [ActivatorUtilitiesConstructor]
        public OffsetsDbContext(DbContextOptions options)
            : base(options)
        {
        }

        [SuppressMessage("ReSharper", "UnusedMember.Local", Justification = "Used to join the transaction")]
        public OffsetsDbContext(SqliteConnection connection)
            : base(new DbContextOptionsBuilder().UseSqlite(connection).Options)
        {
        }

        [SuppressMessage("ReSharper", "UnusedMember.Local", Justification = "Used by Entity Framework")]
        public DbSet<SilverbackStoredOffset> KafkaOffsets { get; set; } = null!;
    }
}
