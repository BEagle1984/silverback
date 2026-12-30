// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class ConsumedApplicationMessageTests
{
    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, true)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, true)]
    public void IsAcknowledgmentRequired_ShouldReturnFalseOnlyForQoS0(MqttQualityOfServiceLevel qualityOfServiceLevel, bool expected)
    {
        using ConsumerChannel channel = new(10, 0, Substitute.For<ISilverbackLogger>());
        ConsumedApplicationMessage message = new(
            new MqttApplicationMessageReceivedEventArgs(
                "client1",
                new MqttApplicationMessage
                {
                    Topic = "some-topic",
                    QualityOfServiceLevel = qualityOfServiceLevel
                },
                new MqttPublishPacket(),
                (_, _) => Task.CompletedTask),
            channel,
            1);

        message.IsAcknowledgmentRequired.ShouldBe(expected);
    }
}
