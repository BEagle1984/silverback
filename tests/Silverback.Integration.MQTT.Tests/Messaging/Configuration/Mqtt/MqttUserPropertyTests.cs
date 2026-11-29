// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Text;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public class MqttUserPropertyTests
{
    [Fact]
    public void Validate_ShouldNotThrow_WhenIsValid()
    {
        MqttUserProperty configuration = new("name", "value");

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Validate_ShouldThrow_WhenNameIsNullOrEmpty(string? name)
    {
        MqttUserProperty configuration = new(name!, "value");

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("The user property Name is required.");
    }

    [Theory]
    [InlineData("value", "value")]
    [InlineData(null, "")]
    public void ToMqttNetType_ShouldMapNameAndValue(string? value, string expectedValue)
    {
        MqttUserProperty property = new("name", value);

        MQTTnet.Packets.MqttUserProperty mqttProperty = property.ToMqttNetType();

        mqttProperty.Name.ShouldBe("name");
        mqttProperty.ValueBuffer.ToArray().ShouldBe(Encoding.UTF8.GetBytes(expectedValue));
    }
}
