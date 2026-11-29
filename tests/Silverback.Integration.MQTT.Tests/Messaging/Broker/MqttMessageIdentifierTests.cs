// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker;

public class MqttMessageIdentifierTests
{
    [Fact]
    public void ToLogString_ShouldReturnMessageId()
    {
        MqttMessageIdentifier identifier = new("client1", "message1");

        string logString = identifier.ToLogString();

        logString.ShouldBe("message1");
    }

    [Fact]
    public void ToVerboseLogString_ShouldReturnClientIdAndMessageId()
    {
        MqttMessageIdentifier identifier = new("client1", "message1");

        string logString = identifier.ToVerboseLogString();

        logString.ShouldBe("client1@message1");
    }

    [Theory]
    [InlineData("client1", "message1", true)]
    [InlineData("client2", "message1", false)]
    [InlineData("client1", "message2", false)]
    public void Equals_ShouldCompareClientIdAndMessageId(string clientId, string messageId, bool expected)
    {
        MqttMessageIdentifier identifier = new("client1", "message1");
        IBrokerMessageIdentifier other = new MqttMessageIdentifier(clientId, messageId);

        bool result = identifier.Equals(other);

        result.ShouldBe(expected);
    }

    [Fact]
    public void Equals_ShouldReturnFalse_WhenOtherIsNotMqttMessageIdentifier()
    {
        MqttMessageIdentifier identifier = new("client1", "message1");

        bool result = identifier.Equals(new TestOffset("client1", "message1"));

        result.ShouldBeFalse();
    }
}
