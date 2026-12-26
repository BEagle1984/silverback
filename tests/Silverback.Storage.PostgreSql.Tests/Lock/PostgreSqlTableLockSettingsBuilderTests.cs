// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Lock;
using Xunit;

namespace Silverback.Tests.Storage.PostgreSql.Lock;

public class PostgreSqlTableLockSettingsBuilderTests
{
    [Fact]
    public void Build_ShouldBuildSettings()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        DistributedLockSettings settings = builder.Build();

        settings.ShouldBeOfType<PostgreSqlTableLockSettings>();
        settings.ShouldBe(new PostgreSqlTableLockSettings("my-lock", "connection-string"));
    }

    [Fact]
    public void UseTable_ShouldSetLocksTableName()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        DistributedLockSettings settings = builder.UseTable("test-locks").Build();

        settings.ShouldBeOfType<PostgreSqlTableLockSettings>().TableName.ShouldBe("test-locks");
    }

    [Fact]
    public void WithDbCommandTimeout_ShouldSetDbCommandTimeout()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        DistributedLockSettings settings = builder.WithDbCommandTimeout(TimeSpan.FromSeconds(42)).Build();

        settings.ShouldBeOfType<PostgreSqlTableLockSettings>().DbCommandTimeout.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void WithCreateTableTimeout_ShouldSetCreateTableTimeout()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        DistributedLockSettings settings = builder.WithCreateTableTimeout(TimeSpan.FromSeconds(42)).Build();

        settings.ShouldBeOfType<PostgreSqlTableLockSettings>().CreateTableTimeout.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void WithAcquireInterval_ShouldSetAcquireInterval()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        DistributedLockSettings settings = builder.WithAcquireInterval(TimeSpan.FromSeconds(42)).Build();

        settings.ShouldBeOfType<PostgreSqlTableLockSettings>().AcquireInterval.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void WithHeartbeatInterval_ShouldSetHeartbeatInterval()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        DistributedLockSettings settings = builder.WithHeartbeatInterval(TimeSpan.FromSeconds(2)).Build();

        settings.ShouldBeOfType<PostgreSqlTableLockSettings>().HeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void WithLockTimeout_ShouldSetLockTimeout()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        DistributedLockSettings settings = builder.WithLockTimeout(TimeSpan.FromSeconds(42)).Build();

        settings.ShouldBeOfType<PostgreSqlTableLockSettings>().LockTimeout.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void Build_ShouldThrow_WhenSettingsAreNotValid()
    {
        PostgreSqlTableLockSettingsBuilder builder = new("my-lock", "connection-string");

        Action act = () => builder.WithHeartbeatInterval(TimeSpan.FromSeconds(10)).WithLockTimeout(TimeSpan.FromSeconds(5)).Build();

        act.ShouldThrow<SilverbackConfigurationException>().Message.ShouldBe("LockTimeout must be greater than HeartbeatInterval.");
    }
}
