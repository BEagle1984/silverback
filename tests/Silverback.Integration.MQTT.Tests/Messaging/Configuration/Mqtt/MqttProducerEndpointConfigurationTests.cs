// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Messaging.Sequences.Chunking;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public class MqttProducerEndpointConfigurationTests
{
    [Fact]
    public void Validate_ShouldNotThrow_WhenIsValid()
    {
        MqttProducerEndpointConfiguration configuration = GetValidConfiguration();

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenSerializerIsNull()
    {
        MqttProducerEndpointConfiguration configuration = GetValidConfiguration() with { Serializer = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenEndpointIsNull()
    {
        MqttProducerEndpointConfiguration configuration = GetValidConfiguration() with { EndpointResolver = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenChunkingIsEnabled()
    {
        MqttProducerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            Chunk = new ProducerChunkSettings { Size = 42 }
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    private static MqttProducerEndpointConfiguration GetValidConfiguration() =>
        new()
        {
            EndpointResolver = new MqttStaticProducerEndpointResolver("topic")
        };
}
