// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using Silverback.Storage.DataAccess;
using Silverback.Util;

namespace Silverback.Messaging.Producing.TransactionalOutbox;

/// <summary>
///     Writes to the PostgreSql outbox.
/// </summary>
public class PostgreSqlOutboxWriter : IOutboxWriter
{
    private readonly PostgreSqlOutboxSettings _settings;

    private readonly TimeProvider _timeProvider;

    private readonly PostgreSqlDataAccess _dataAccess;

    private readonly string _insertSql;

    /// <summary>
    ///     Initializes a new instance of the <see cref="PostgreSqlOutboxWriter" /> class.
    /// </summary>
    /// <param name="settings">
    ///     The outbox settings.
    /// </param>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to set the creation timestamp of the messages.
    /// </param>
    public PostgreSqlOutboxWriter(PostgreSqlOutboxSettings settings, TimeProvider timeProvider)
    {
        _settings = Check.NotNull(settings);
        _timeProvider = Check.NotNull(timeProvider);
        _dataAccess = new PostgreSqlDataAccess(settings.ConnectionString);

        _insertSql = $"INSERT INTO \"{settings.TableName}\" (" +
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

    /// <inheritdoc cref="AddAsync(OutboxMessage,ISilverbackContext?,CancellationToken)" />
    public Task AddAsync(OutboxMessage outboxMessage, ISilverbackContext? context = null, CancellationToken cancellationToken = default)
    {
        Check.NotNull(outboxMessage);

        return _dataAccess.ExecuteNonQueryAsync(
            _insertSql,
            [
                new NpgsqlParameter("@Content", NpgsqlDbType.Bytea)
                {
                    Value = outboxMessage.Content == null ? DBNull.Value : outboxMessage.Content
                },
                new NpgsqlParameter("@Headers", NpgsqlDbType.Text)
                {
                    Value = outboxMessage.Headers == null ? DBNull.Value : JsonSerializer.Serialize(outboxMessage.Headers)
                },
                new NpgsqlParameter("@EndpointName", NpgsqlDbType.Text)
                {
                    Value = outboxMessage.EndpointName
                },
                new NpgsqlParameter("@Created", NpgsqlDbType.TimestampTz)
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
                new NpgsqlParameter("@Content", NpgsqlDbType.Bytea),
                new NpgsqlParameter("@Headers", NpgsqlDbType.Text),
                new NpgsqlParameter("@EndpointName", NpgsqlDbType.Text),
                new NpgsqlParameter("@Created", NpgsqlDbType.TimestampTz)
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
                new NpgsqlParameter("@Content", NpgsqlDbType.Bytea),
                new NpgsqlParameter("@Headers", NpgsqlDbType.Text),
                new NpgsqlParameter("@EndpointName", NpgsqlDbType.Text),
                new NpgsqlParameter("@Created", NpgsqlDbType.TimestampTz)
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
