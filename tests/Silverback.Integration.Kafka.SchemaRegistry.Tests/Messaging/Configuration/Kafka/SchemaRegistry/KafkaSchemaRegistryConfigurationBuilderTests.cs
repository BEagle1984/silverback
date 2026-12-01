// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Messaging.Configuration.Kafka.SchemaRegistry;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.SchemaRegistry.Messaging.Configuration.Kafka.SchemaRegistry;

public class KafkaSchemaRegistryConfigurationBuilderTests
{
    [Fact]
    public void Build_ShouldThrow_WhenConfigurationIsNotValid()
    {
        KafkaSchemaRegistryConfigurationBuilder builder = new();

        Action act = () => builder.Build();

        act.ShouldThrow<SilverbackConfigurationException>();
    }

    [Fact]
    public void Build_ShouldReturnNewConfiguration_WhenReused()
    {
        KafkaSchemaRegistryConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder.WithRequestTimeoutMs(42);
        KafkaSchemaRegistryConfiguration configuration1 = builder.Build();

        builder.WithRequestTimeoutMs(12);
        KafkaSchemaRegistryConfiguration configuration2 = builder.Build();

        configuration1.RequestTimeoutMs.ShouldBe(42);
        configuration2.RequestTimeoutMs.ShouldBe(12);
    }

    [Fact]
    public void EnableSslCertificateVerification_ShouldSetEnableSslCertificateVerification()
    {
        KafkaSchemaRegistryConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder.EnableSslCertificateVerification();

        KafkaSchemaRegistryConfiguration configuration = builder.Build();
        configuration.EnableSslCertificateVerification.ShouldBe(true);
    }

    [Fact]
    public void DisableSslCertificateVerification_ShouldSetEnableSslCertificateVerification()
    {
        KafkaSchemaRegistryConfigurationBuilder builder = GetBuilderWithValidConfiguration();
        builder.EnableSslCertificateVerification();

        builder.DisableSslCertificateVerification();

        KafkaSchemaRegistryConfiguration configuration = builder.Build();
        configuration.EnableSslCertificateVerification.ShouldBe(false);
    }

    private static KafkaSchemaRegistryConfigurationBuilder GetBuilderWithValidConfiguration() =>
        new KafkaSchemaRegistryConfigurationBuilder().WithUrl("server");
}
