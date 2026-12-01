// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public class KafkaClientConfigurationBuilderTests
{
    [Fact]
    public void Build_ShouldThrow_WhenConfigurationIsNotValid()
    {
        KafkaClientConfigurationBuilder builder = new();

        Action act = () => builder.Build();

        act.ShouldThrow<BrokerConfigurationException>().Message.ShouldBe("BootstrapServers is required.");
    }

    [Theory]
    [InlineData(nameof(KafkaClientConfigurationBuilder.EnableSparseTopicMetadataRefresh), nameof(KafkaClientConfiguration.TopicMetadataRefreshSparse), true)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.DisableSparseTopicMetadataRefresh), nameof(KafkaClientConfiguration.TopicMetadataRefreshSparse), false)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.EnableSocketKeepalive), nameof(KafkaClientConfiguration.SocketKeepaliveEnable), true)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.DisableSocketKeepalive), nameof(KafkaClientConfiguration.SocketKeepaliveEnable), false)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.DisableSocketNagle), nameof(KafkaClientConfiguration.SocketNagleDisable), true)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.EnableSocketNagle), nameof(KafkaClientConfiguration.SocketNagleDisable), false)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.EnableApiVersionRequest), nameof(KafkaClientConfiguration.ApiVersionRequest), true)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.DisableApiVersionRequest), nameof(KafkaClientConfiguration.ApiVersionRequest), false)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.EnableSslCertificateVerification), nameof(KafkaClientConfiguration.EnableSslCertificateVerification), true)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.DisableSslCertificateVerification), nameof(KafkaClientConfiguration.EnableSslCertificateVerification), false)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.EnableSaslOauthbearerUnsecureJwt), nameof(KafkaClientConfiguration.EnableSaslOauthbearerUnsecureJwt), true)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.DisableSaslOauthbearerUnsecureJwt), nameof(KafkaClientConfiguration.EnableSaslOauthbearerUnsecureJwt), false)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.EnableMetricsPush), nameof(KafkaClientConfiguration.EnableMetricsPush), true)]
    [InlineData(nameof(KafkaClientConfigurationBuilder.DisableMetricsPush), nameof(KafkaClientConfiguration.EnableMetricsPush), false)]
    public void FlagMethod_ShouldSetFlag(string methodName, string propertyName, bool expectedValue)
    {
        KafkaClientConfigurationBuilder builder = new KafkaClientConfigurationBuilder().WithBootstrapServers("PLAINTEXT://tests");

        object? returnedBuilder = typeof(KafkaClientConfigurationBuilder).GetMethod(methodName, Type.EmptyTypes)!.Invoke(builder, null);

        returnedBuilder.ShouldBeSameAs(builder);
        KafkaClientConfiguration configuration = builder.Build();
        typeof(KafkaClientConfiguration).GetProperty(propertyName)!.GetValue(configuration).ShouldBe(expectedValue);
    }
}
