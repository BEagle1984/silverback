// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Net;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public class MqttClientTcpConfigurationTests
{
    [Fact]
    public void Validate_ShouldNotThrow_WhenIsValid()
    {
        MqttClientTcpConfiguration configuration = GetValidConfiguration();

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenRemoteEndpointIsNull()
    {
        MqttClientTcpConfiguration configuration = GetValidConfiguration() with { RemoteEndpoint = null };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("Channel.RemoteEndpoint is required.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenTlsIsNull()
    {
        MqttClientTcpConfiguration configuration = GetValidConfiguration() with { Tls = null! };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("Channel.Tls is required.");
    }

    [Fact]
    public void ToString_ShouldReturnRemoteEndpoint()
    {
        MqttClientTcpConfiguration configuration = GetValidConfiguration() with
        {
            RemoteEndpoint = new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1234)
        };

        string result = configuration.ToString();

        result.ShouldBe("1.2.3.4:1234");
    }

    [Fact]
    public void ToString_ShouldReturnPlaceholder_WhenRemoteEndpointIsNull()
    {
        MqttClientTcpConfiguration configuration = GetValidConfiguration() with { RemoteEndpoint = null };

        string result = configuration.ToString();

        result.ShouldBe("[undefined remote endpoint]");
    }

    [Fact]
    public void ToString_ShouldReturnPlaceholder_WhenRemoteEndpointStringIsNull()
    {
        MqttClientTcpConfiguration configuration = GetValidConfiguration() with { RemoteEndpoint = new NullStringEndPoint() };

        string result = configuration.ToString();

        result.ShouldBe("[undefined remote endpoint]");
    }

    private static MqttClientTcpConfiguration GetValidConfiguration() => new()
    {
        RemoteEndpoint = new DnsEndPoint("test", 1883),
        Tls = new MqttClientTlsConfiguration
        {
            UseTls = false
        }
    };

    private sealed class NullStringEndPoint : EndPoint
    {
        public override string? ToString() => null;
    }
}
