// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Net;
using MQTTnet;
using MQTTnet.Protocol;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Broker.Mqtt.Mocks;

public class SubscriptionTests
{
    [Theory]
    [InlineData("tcp://server:1883", "tcp://server:1883", true)]
    [InlineData("tcp://server:1883", "tcp://other:1883", false)]
    [InlineData("tcp://server:1883", "tcp://server:1884", false)]
    [InlineData("ws://server/mqtt", "ws://server/mqtt", true)]
    [InlineData("ws://server/mqtt", "WS://SERVER/MQTT", true)]
    [InlineData("ws://server/mqtt", "ws://other/mqtt", false)]
    [InlineData("tcp://server:1883", "ws://server/mqtt", false)]
    [InlineData("ws://server/mqtt", "tcp://server:1883", false)]
    public void IsMatch_ShouldMatchMessagesPublishedToSameBrokerOnly(string subscriberServer, string publisherServer, bool expectedResult)
    {
        Subscription subscription = new(CreateOptions(subscriberServer), "topic", MqttQualityOfServiceLevel.AtLeastOnce);

        bool result = subscription.IsMatch(CreateMessage("topic"), CreateOptions(publisherServer));

        result.ShouldBe(expectedResult);
    }

    [Fact]
    public void IsMatch_ShouldReturnFalse_WhenPublisherHasNoChannel()
    {
        Subscription subscription = new(CreateOptions("tcp://server:1883"), "topic", MqttQualityOfServiceLevel.AtLeastOnce);

        bool result = subscription.IsMatch(CreateMessage("topic"), new MqttClientOptions());

        result.ShouldBeFalse();
    }

    [Fact]
    public void IsMatch_ShouldReturnFalse_WhenTopicDoesNotMatch()
    {
        Subscription subscription = new(CreateOptions("tcp://server:1883"), "topic/+", MqttQualityOfServiceLevel.AtLeastOnce);

        bool result = subscription.IsMatch(CreateMessage("other/a"), CreateOptions("tcp://server:1883"));

        result.ShouldBeFalse();
    }

    [Fact]
    public void Constructor_ShouldKeepSharedSubscriptionPrefixInFilterAndMatchActualTopic()
    {
        Subscription subscription = new(CreateOptions("tcp://server:1883"), "$share/group/topic", MqttQualityOfServiceLevel.ExactlyOnce);

        subscription.Filter.ShouldBe("$share/group/topic");
        subscription.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.ExactlyOnce);
        subscription.IsMatch(CreateMessage("topic"), CreateOptions("tcp://server:1883")).ShouldBeTrue();
    }

    private static MqttClientOptions CreateOptions(string server)
    {
        Uri serverUri = new(server);

        IMqttClientChannelOptions channelOptions = serverUri.Scheme == "tcp"
            ? new MqttClientTcpOptions
            {
                RemoteEndpoint = new DnsEndPoint(serverUri.Host, serverUri.Port)
            }
            : new MqttClientWebSocketOptions
            {
                Uri = server
            };

        return new MqttClientOptions
        {
            ChannelOptions = channelOptions
        };
    }

    private static MqttApplicationMessage CreateMessage(string topic) =>
        new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .Build();
}
