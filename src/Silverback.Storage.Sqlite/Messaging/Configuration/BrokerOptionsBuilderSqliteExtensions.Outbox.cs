// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Configuration;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Storage;
using Silverback.Util;

namespace Silverback.Messaging.Configuration;

/// <content>
///     Adds the <see cref="AddSqliteOutbox" /> method to the <see cref="BrokerOptionsBuilder" />.
/// </content>
public static partial class BrokerOptionsBuilderSqliteExtensions
{
    /// <summary>
    ///     Replaces all outboxes with the SQLite version, better suitable for testing.
    /// </summary>
    /// <param name="builder">
    ///     The <see cref="BrokerOptionsBuilder" /> that references the <see cref="IServiceCollection" /> to add the services to.
    /// </param>
    /// <param name="connectionString">
    ///     The connection string to the SQLite database.
    /// </param>
    /// <returns>
    ///     The <see cref="BrokerOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public static BrokerOptionsBuilder UseSqliteOutbox(this BrokerOptionsBuilder builder, string connectionString)
    {
        Check.NotNull(builder);

        (OutboxReaderFactory readerFactory, OutboxWriterFactory writerFactory) = AddSqliteOutboxFactories(builder);

        readerFactory.OverrideFactories((settings, serviceProvider) => new SqliteOutboxReader(
            MapSqliteSettings(settings, connectionString),
            serviceProvider.GetRequiredService<TimeProvider>()));
        writerFactory.OverrideFactories((settings, serviceProvider) => new SqliteOutboxWriter(
            MapSqliteSettings(settings, connectionString),
            serviceProvider.GetRequiredService<TimeProvider>()));

        return builder;
    }

    /// <summary>
    ///     Adds the SQLite outbox.
    /// </summary>
    /// <param name="builder">
    ///     The <see cref="BrokerOptionsBuilder" /> that references the <see cref="IServiceCollection" /> to add the services to.
    /// </param>
    /// <returns>
    ///     The <see cref="BrokerOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public static BrokerOptionsBuilder AddSqliteOutbox(this BrokerOptionsBuilder builder)
    {
        Check.NotNull(builder);

        AddSqliteOutboxFactories(builder);

        return builder;
    }

    private static (OutboxReaderFactory ReaderFactory, OutboxWriterFactory WriterFactory) AddSqliteOutboxFactories(BrokerOptionsBuilder builder)
    {
        OutboxReaderFactory? readerFactory = builder.SilverbackBuilder.Services.GetSingletonServiceInstance<OutboxReaderFactory>();
        OutboxWriterFactory? writerFactory = builder.SilverbackBuilder.Services.GetSingletonServiceInstance<OutboxWriterFactory>();

        if (readerFactory == null || writerFactory == null)
            throw new InvalidOperationException("OutboxReaderFactory/OutboxWriterFactory not found, WithConnectionToMessageBroker has not been called.");

        if (!readerFactory.HasFactory<SqliteOutboxSettings>())
        {
            readerFactory.AddFactory<SqliteOutboxSettings>((settings, serviceProvider) => new SqliteOutboxReader(
                settings,
                serviceProvider.GetRequiredService<TimeProvider>()));
        }

        if (!writerFactory.HasFactory<SqliteOutboxSettings>())
        {
            writerFactory.AddFactory<SqliteOutboxSettings>((settings, serviceProvider) => new SqliteOutboxWriter(
                settings,
                serviceProvider.GetRequiredService<TimeProvider>()));
        }

        builder.SilverbackBuilder.AddInMemoryLock();

        return (readerFactory, writerFactory);
    }

    private static SqliteOutboxSettings MapSqliteSettings(OutboxSettings settings, string connectionString)
    {
        if (settings is SqliteOutboxSettings sqliteSettings)
            return sqliteSettings;

        sqliteSettings = new SqliteOutboxSettings(connectionString);

        if (settings is IDatabaseConnectionSettings databaseSettings)
        {
            sqliteSettings = sqliteSettings with
            {
                DbCommandTimeout = databaseSettings.DbCommandTimeout,
                CreateTableTimeout = databaseSettings.CreateTableTimeout
            };
        }

        return sqliteSettings;
    }
}
