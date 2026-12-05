// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Silverback.Tests.Integration.E2E.TestHost.Database;

public sealed class PostgresContainerFixture : IAsyncDisposable
{
    private const string Image = "postgres:18";

    // The image's VOLUME path: the tmpfs must cover it exactly, otherwise Docker still creates an anonymous volume for it. Update it
    // together with the image tag.
    private const string DataPath = "/var/lib/postgresql";

    private PostgreSqlContainer? _postgresContainer;

    private string? _connectionString;

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test code")]
    public async Task<string> GetNewConnectionStringAsync()
    {
        string connectionString = await EnsureContainerInitializedAsync();

        string databaseName = Guid.NewGuid().ToString("N");
        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE \"{databaseName}\"";
        await command.ExecuteNonQueryAsync();
        await connection.CloseAsync();

        return new NpgsqlConnectionStringBuilder(connectionString) { Database = databaseName }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        if (_postgresContainer == null)
            return;

        await _postgresContainer.DisposeAsync();
        _postgresContainer = null;
    }

    private async Task<string> EnsureContainerInitializedAsync()
    {
        if (_connectionString != null)
            return _connectionString;

        PostgreSqlContainer postgresContainer = new PostgreSqlBuilder(Image)
            .WithTmpfsMount(DataPath)
            .Build();

        try
        {
            await postgresContainer.StartAsync();
        }
        catch
        {
            await postgresContainer.DisposeAsync();
            throw;
        }

        _postgresContainer = postgresContainer;
        _connectionString = new NpgsqlConnectionStringBuilder(postgresContainer.GetConnectionString())
        {
            Pooling = true,
            MaxPoolSize = 100,
            ConnectionLifetime = 0
        }.ConnectionString;

        return _connectionString;
    }
}
