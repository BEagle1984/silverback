// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Silverback.Storage.DataAccess;
using Silverback.Util;

namespace Silverback.Messaging.Producing.TransactionalOutbox;

/// <summary>
///     Writes to the SQLite outbox.
/// </summary>
public class SqliteOutboxWriter : IOutboxWriter
{
    private readonly SqliteOutboxSettings _settings;

    private readonly TimeProvider _timeProvider;

    private readonly SqliteDataAccess _dataAccess;

    private readonly string _insertSql;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SqliteOutboxWriter" /> class.
    /// </summary>
    /// <param name="settings">
    ///     The outbox settings.
    /// </param>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to set the creation timestamp of the messages.
    /// </param>
    public SqliteOutboxWriter(SqliteOutboxSettings settings, TimeProvider timeProvider)
    {
        _settings = Check.NotNull(settings);
        _timeProvider = Check.NotNull(timeProvider);
        _dataAccess = new SqliteDataAccess(settings.ConnectionString);

        _insertSql = $"INSERT INTO {settings.TableName} (" +
                     "Content," +
                     "Headers," +
                     "EndpointName," +
                     "Created" +
                     ") VALUES (" +
                     "@Content," +
                     "@Headers," +
                     "@EndpointName," +
                     "@Created)";
    }

    /// <inheritdoc cref="AddAsync(OutboxMessage,ISilverbackContext,CancellationToken)" />
    public Task AddAsync(OutboxMessage outboxMessage, ISilverbackContext? context = null, CancellationToken cancellationToken = default)
    {
        Check.NotNull(outboxMessage);

        return _dataAccess.ExecuteNonQueryAsync(
            _insertSql,
            [
                new SqliteParameter("@Content", SqliteType.Blob)
                {
                    Value = outboxMessage.Content == null ? DBNull.Value : outboxMessage.Content
                },
                new SqliteParameter("@Headers", SqliteType.Text)
                {
                    Value = outboxMessage.Headers == null ? DBNull.Value : JsonSerializer.Serialize(outboxMessage.Headers)
                },
                new SqliteParameter("@EndpointName", SqliteType.Text)
                {
                    Value = outboxMessage.EndpointName
                },
                new SqliteParameter("@Created", SqliteType.Integer)
                {
                    Value = _timeProvider.GetUtcNow().UtcDateTime
                }
            ],
            _settings.DbCommandTimeout,
            context,
            cancellationToken);
    }

    /// <inheritdoc cref="AddAsync(IEnumerable{OutboxMessage},ISilverbackContext?,CancellationToken)" />
    public Task AddAsync(
        IEnumerable<OutboxMessage> outboxMessages,
        ISilverbackContext? context = null,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(outboxMessages);

        return _dataAccess.ExecuteNonQueryAsync(
            outboxMessages,
            _insertSql,
            [
                new SqliteParameter("@Content", SqliteType.Blob),
                new SqliteParameter("@Headers", SqliteType.Text),
                new SqliteParameter("@EndpointName", SqliteType.Text),
                new SqliteParameter("@Created", SqliteType.Integer)
                {
                    Value = _timeProvider.GetUtcNow().UtcDateTime
                }
            ],
            (outboxMessage, parameters) =>
            {
                parameters[0].Value = outboxMessage.Content == null ? DBNull.Value : outboxMessage.Content;
                parameters[1].Value = outboxMessage.Headers == null ? DBNull.Value : JsonSerializer.Serialize(outboxMessage.Headers);
                parameters[2].Value = outboxMessage.EndpointName;
            },
            _settings.DbCommandTimeout,
            context,
            cancellationToken);
    }

    /// <inheritdoc cref="AddAsync(IAsyncEnumerable{OutboxMessage},ISilverbackContext?,CancellationToken)" />
    public Task AddAsync(
        IAsyncEnumerable<OutboxMessage> outboxMessages,
        ISilverbackContext? context = null,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(outboxMessages);

        return _dataAccess.ExecuteNonQueryAsync(
            outboxMessages,
            _insertSql,
            [
                new SqliteParameter("@Content", SqliteType.Blob),
                new SqliteParameter("@Headers", SqliteType.Text),
                new SqliteParameter("@EndpointName", SqliteType.Text),
                new SqliteParameter("@Created", SqliteType.Integer)
                {
                    Value = _timeProvider.GetUtcNow().UtcDateTime
                }
            ],
            (outboxMessage, parameters) =>
            {
                parameters[0].Value = outboxMessage.Content == null ? DBNull.Value : outboxMessage.Content;
                parameters[1].Value = outboxMessage.Headers == null ? DBNull.Value : JsonSerializer.Serialize(outboxMessage.Headers);
                parameters[2].Value = outboxMessage.EndpointName;
            },
            _settings.DbCommandTimeout,
            context,
            cancellationToken);
    }
}
