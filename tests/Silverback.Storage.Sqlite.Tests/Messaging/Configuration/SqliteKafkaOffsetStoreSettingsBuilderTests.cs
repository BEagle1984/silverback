// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Xunit;

namespace Silverback.Tests.Storage.Sqlite.Messaging.Configuration;

public class SqliteKafkaOffsetStoreSettingsBuilderTests
{
    [Fact]
    public void Build_ShouldBuildDefaultSettings()
    {
        SqliteKafkaOffsetStoreSettingsBuilder builder = new("connection-string");

        KafkaOffsetStoreSettings settings = builder.Build();

        settings.ShouldBe(new SqliteKafkaOffsetStoreSettings("connection-string"));
    }

    [Fact]
    public void UseTable_ShouldSetOffsetStoreTableName()
    {
        SqliteKafkaOffsetStoreSettingsBuilder builder = new("connection-string");

        KafkaOffsetStoreSettings settings = builder.UseTable("test-offsetStore").Build();

        settings.ShouldBeOfType<SqliteKafkaOffsetStoreSettings>().TableName.ShouldBe("test-offsetStore");
    }

    [Fact]
    public void WithDbCommandTimeout_ShouldSetDbCommandTimeout()
    {
        SqliteKafkaOffsetStoreSettingsBuilder builder = new("connection-string");

        KafkaOffsetStoreSettings settings = builder.WithDbCommandTimeout(TimeSpan.FromSeconds(20)).Build();

        settings.ShouldBeOfType<SqliteKafkaOffsetStoreSettings>().DbCommandTimeout.ShouldBe(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void WithCreateTableTimeout_ShouldSetCreateTableTimeout()
    {
        SqliteKafkaOffsetStoreSettingsBuilder builder = new("connection-string");

        KafkaOffsetStoreSettings settings = builder.WithCreateTableTimeout(TimeSpan.FromSeconds(40)).Build();

        settings.ShouldBeOfType<SqliteKafkaOffsetStoreSettings>().CreateTableTimeout.ShouldBe(TimeSpan.FromSeconds(40));
    }

    [Fact]
    public void Build_ShouldThrow_WhenSettingsAreNotValid()
    {
        SqliteKafkaOffsetStoreSettingsBuilder builder = new("connection-string");

        Action act = () => builder.WithDbCommandTimeout(TimeSpan.Zero).Build();

        act.ShouldThrow<SilverbackConfigurationException>().Message.ShouldBe("DbCommandTimeout must be greater than zero.");
    }
}
