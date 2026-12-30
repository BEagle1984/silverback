// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using Silverback.Messaging.Broker;
using Silverback.Storage.DataAccess;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.KafkaOffsetStore;

/// <summary>
///     Stores the latest consumed offsets in PostgreSql.
/// </summary>
public class PostgreSqlKafkaOffsetStore : IKafkaOffsetStore
{
    private readonly PostgreSqlKafkaOffsetStoreSettings _settings;

    private readonly PostgreSqlDataAccess _dataAccess;

    private readonly string _getQuerySql;

    private readonly string _upsertSql;

    /// <summary>
    ///     Initializes a new instance of the <see cref="PostgreSqlKafkaOffsetStore" /> class.
    /// </summary>
    /// <param name="settings">
    ///     The offset store settings.
    /// </param>
    public PostgreSqlKafkaOffsetStore(PostgreSqlKafkaOffsetStoreSettings settings)
    {
        _settings = Check.NotNull(settings);
        _dataAccess = new PostgreSqlDataAccess(_settings.ConnectionString);

        _getQuerySql = $"SELECT \"Topic\", \"Partition\", \"Offset\" FROM \"{settings.TableName}\" WHERE \"GroupId\" = @GroupId";

        _upsertSql = $"INSERT INTO \"{settings.TableName}\" AS \"Stored\" (\"GroupId\", \"Topic\", \"Partition\", \"Offset\") " +
                     "VALUES(@GroupId, @Topic, @Partition, @Offset) " +
                     "ON CONFLICT (\"GroupId\", \"Topic\", \"Partition\") DO UPDATE SET \"Offset\" = EXCLUDED.\"Offset\" " +
                     "WHERE @Replace OR \"Stored\".\"Offset\" < EXCLUDED.\"Offset\"";
    }

    /// <inheritdoc cref="IKafkaOffsetStore.GetStoredOffsets" />
    public IReadOnlyCollection<KafkaOffset> GetStoredOffsets(string groupId) =>
        _dataAccess.ExecuteQuery(
            reader => new KafkaOffset(reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2)),
            _getQuerySql,
            [
                new NpgsqlParameter("@GroupId", NpgsqlDbType.Text)
                {
                    Value = groupId
                }
            ],
            _settings.DbCommandTimeout);

    /// <inheritdoc cref="IKafkaOffsetStore.StoreOffsetsAsync" />
    public Task StoreOffsetsAsync(string groupId, IReadOnlyCollection<KafkaOffsetUpdate> offsets, ISilverbackContext? context = null) =>
        _dataAccess.ExecuteNonQueryAsync(
            Check.NotNull(offsets),
            _upsertSql,
            [
                new NpgsqlParameter("@GroupId", NpgsqlDbType.Text)
                {
                    Value = groupId
                },
                new NpgsqlParameter("@Topic", NpgsqlDbType.Text),
                new NpgsqlParameter("@Partition", NpgsqlDbType.Integer),
                new NpgsqlParameter("@Offset", NpgsqlDbType.Bigint),
                new NpgsqlParameter("@Replace", NpgsqlDbType.Boolean)
            ],
            (update, parameters) =>
            {
                parameters[1].Value = update.Offset.TopicPartition.Topic;
                parameters[2].Value = update.Offset.TopicPartition.Partition.Value;
                parameters[3].Value = update.Offset.Offset.Value;
                parameters[4].Value = update.Replace;
            },
            _settings.DbCommandTimeout,
            context);
}
