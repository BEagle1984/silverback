// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using MQTTnet;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Integration.Mqtt.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class MqttConsumerEndpointLookupTests
{
    [Theory]
    [InlineData("named", 0, null)]
    [InlineData("topic1,topic2", 0, null)]
    [InlineData("topic2", 0, "topic2")]
    [InlineData("$share/group/topic2", 0, "topic2")]
    [InlineData("shared", 1, "shared")]
    [InlineData("$share/group/shared", 1, "shared")]
    [InlineData("$share/other/shared", 1, "shared")]
    [InlineData("sensors/a", 2, "sensors/a")]
    [InlineData("$share/other/sensors/a", 2, "sensors/a")]
    [InlineData("sensors/+", 2, "sensors/+")]
    [InlineData("$share/other/sensors/+", 2, "sensors/+")]
    public void Find_ShouldReturnEndpoint_WhenNameOrTopicMatches(string endpointName, int expectedEndpointIndex, string? expectedTopic)
    {
        MqttConsumer consumer = CreateConsumer();

        ConsumerEndpointMatch<MqttConsumer, MqttConsumerEndpointConfiguration> match =
            MqttConsumerEndpointLookup.Find([consumer], endpointName).ShouldNotBeNull();

        match.Consumer.ShouldBeSameAs(consumer);
        match.EndpointConfiguration.ShouldBeSameAs(consumer.EndpointsConfiguration.ElementAt(expectedEndpointIndex));
        match.Topic.ShouldBe(expectedTopic);
    }

    [Theory]
    [InlineData("topic3")]
    [InlineData("sensors/a/b")]
    [InlineData("sensors/#")]
    [InlineData("$share/group/sensors/#")]
    public void Find_ShouldReturnNull_WhenNothingMatches(string endpointName) =>
        MqttConsumerEndpointLookup.Find([CreateConsumer()], endpointName).ShouldBeNull();

    [Fact]
    public void Find_ShouldIgnoreConsumersOfOtherBrokers()
    {
        IConsumer otherConsumer = Substitute.For<IConsumer>();
        otherConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic")]);

        MqttConsumerEndpointLookup.Find([otherConsumer], "topic").ShouldBeNull();
    }

    [Theory]
    [InlineData("topic", true)]
    [InlineData("", false)]
    public void IsMatchingPattern_ShouldIgnoreEmptyTopic(string topic, bool expected)
    {
        MqttConsumerEndpointConfiguration endpointConfiguration = new()
        {
            Topics = new ValueReadOnlyCollection<string>(["#", "+"])
        };

        MqttConsumerEndpointLookup.IsMatchingPattern(endpointConfiguration, topic).ShouldBe(expected);
    }

    private static MqttConsumer CreateConsumer()
    {
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("lookup-test-broker")
            .WithClientId("lookup-test")
            .Consume("named", endpoint => endpoint.ConsumeFrom("topic1", "topic2"))
            .Consume(endpoint => endpoint.ConsumeFrom("$share/group/shared", "other"))
            .Consume(endpoint => endpoint.ConsumeFrom("$share/group/sensors/+", "another"))
            .Build();
        MqttClientWrapper client = new(
            "lookup-test",
            Substitute.For<IMqttClient>(),
            configuration,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            TimeProvider.System,
            Substitute.For<ISilverbackLogger>());
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviors.GetBehaviorsList().Returns([]);

        return new MqttConsumer(
            "lookup-test",
            client,
            configuration,
            behaviors,
            MqttServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<MqttConsumer>>());
    }
}
