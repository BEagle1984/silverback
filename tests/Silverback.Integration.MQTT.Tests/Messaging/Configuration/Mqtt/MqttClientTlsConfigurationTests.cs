// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using MQTTnet;
using Shouldly;
using Silverback.Collections;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public class MqttClientTlsConfigurationTests
{
    [Fact]
    public void ToMqttNetType_ShouldMapTrustChain()
    {
        X509Certificate2Collection trustChain = [];
        MqttClientTlsConfiguration configuration = new()
        {
            TrustChain = trustChain
        };

        MqttClientTlsOptions options = configuration.ToMqttNetType();

        options.TrustChain.ShouldBeSameAs(trustChain);
    }

    [Fact]
    public void ToMqttNetType_ShouldMapApplicationProtocols()
    {
        MqttClientTlsConfiguration configuration = new()
        {
            ApplicationProtocols = new[] { SslApplicationProtocol.Http2, SslApplicationProtocol.Http11 }.AsValueReadOnlyCollection()
        };

        MqttClientTlsOptions options = configuration.ToMqttNetType();

        options.ApplicationProtocols.ShouldBe([SslApplicationProtocol.Http2, SslApplicationProtocol.Http11]);
    }

    [Fact]
    public void ToMqttNetType_ShouldNotSetApplicationProtocols_WhenNull()
    {
        MqttClientTlsConfiguration configuration = new();

        MqttClientTlsOptions options = configuration.ToMqttNetType();

        options.ApplicationProtocols.ShouldBeNull();
    }
}
