// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public class KafkaClientConfigurationTests
{
    [Fact]
    public void ToConfluentConfig_ShouldReturnConfluentConfig()
    {
        KafkaClientConfiguration configuration = new()
        {
            BootstrapServers = "PLAINTEXT://tests",
            ClientId = "client-42",
            SocketKeepaliveEnable = true
        };

        ClientConfig confluentConfig = configuration.ToConfluentConfig();

        confluentConfig.BootstrapServers.ShouldBe("PLAINTEXT://tests");
        confluentConfig.ClientId.ShouldBe("client-42");
        confluentConfig.SocketKeepaliveEnable.ShouldBe(true);
    }
}
