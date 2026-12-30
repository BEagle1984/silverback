// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Silverback.Tests.Storage.PostgreSql;

public class PostgresContainerFixture : IAsyncLifetime
{
    private const string Image = "postgres:18";

    // The image's VOLUME path: the tmpfs must cover it exactly, otherwise Docker still creates an anonymous volume for it. Update it
    // together with the image tag.
    private const string DataPath = "/var/lib/postgresql";

    private readonly PostgreSqlContainer _postgresContainer = new PostgreSqlBuilder(Image)
        .WithTmpfsMount(DataPath)
        .WithCommand("-c", "max_connections=500") // Each test keeps the pooled connections to its own database
        .Build();

    private string ConnectionString
    {
        get => field ?? throw new InvalidOperationException("The container is not started.");
        set;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Test code")]
    public string GetNewConnectionString()
    {
        string databaseName = Guid.NewGuid().ToString("N");
        using NpgsqlConnection connection = new(ConnectionString);
        connection.Open();
        using DbCommand command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE \"{databaseName}\"";
        command.ExecuteNonQuery();
        connection.Close();

        return new NpgsqlConnectionStringBuilder(ConnectionString) { Database = databaseName }.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        try
        {
            await _postgresContainer.StartAsync();
        }
        catch
        {
            await _postgresContainer.DisposeAsync();
            throw;
        }

        ConnectionString = new NpgsqlConnectionStringBuilder(_postgresContainer.GetConnectionString())
        {
            Pooling = true,
            MaxPoolSize = 100,
            ConnectionLifetime = 0
        }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        await _postgresContainer.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
