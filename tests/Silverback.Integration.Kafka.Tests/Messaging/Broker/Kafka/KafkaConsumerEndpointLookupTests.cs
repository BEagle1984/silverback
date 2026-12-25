// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Linq;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class KafkaConsumerEndpointLookupTests
{
    [Theory]
    [InlineData("named", null)]
    [InlineData("topic1,topic2[1]", null)]
    [InlineData("topic1", "topic1")]
    [InlineData("topic2", "topic2")]
    public void Find_ShouldReturnEndpoint_WhenNameOrSubscribedTopicMatches(string endpointName, string? expectedTopic)
    {
        KafkaConsumerEndpointConfiguration endpoint = CreateEndpoint(
            "named",
            new TopicPartition("topic1", Partition.Any),
            new TopicPartition("topic2", 1));
        IKafkaConsumer consumer = CreateConsumer(null, CreateEndpoint("other"), endpoint);

        ConsumerEndpointMatch<IKafkaConsumer, KafkaConsumerEndpointConfiguration> match =
            KafkaConsumerEndpointLookup.Find([consumer], endpointName).ShouldNotBeNull();

        match.Consumer.ShouldBeSameAs(consumer);
        match.EndpointConfiguration.ShouldBeSameAs(endpoint);
        match.Topic.ShouldBe(expectedTopic);
    }

    [Theory]
    [InlineData("^orders", null, true)]
    [InlineData("^orders", GroupProtocol.Classic, true)]
    [InlineData("^orders", GroupProtocol.Consumer, false)]
    [InlineData("^orders-.*", GroupProtocol.Consumer, true)]
    [InlineData("^other", null, false)]
    public void Find_ShouldMatchPatternAccordingToGroupProtocol(string pattern, GroupProtocol? groupProtocol, bool expected)
    {
        IKafkaConsumer consumer = CreateConsumer(groupProtocol, CreateEndpoint(pattern, "topic"));

        ConsumerEndpointMatch<IKafkaConsumer, KafkaConsumerEndpointConfiguration>? match =
            KafkaConsumerEndpointLookup.Find([consumer], "orders-eu");

        match?.Topic.ShouldBe("orders-eu");
        (match != null).ShouldBe(expected);
    }

    [Fact]
    public void Find_ShouldMatchPatternOnlyWithSamePattern_WhenEndpointNameIsPattern()
    {
        IKafkaConsumer matchingConsumer = CreateConsumer(null, CreateEndpoint("^.*", "topic"));
        IKafkaConsumer sameConsumer = CreateConsumer(null, CreateEndpoint("^orders", "topic"));

        KafkaConsumerEndpointLookup.Find([matchingConsumer, sameConsumer], "^orders").ShouldNotBeNull().Consumer.ShouldBeSameAs(sameConsumer);
        KafkaConsumerEndpointLookup.Find([matchingConsumer], "^orders").ShouldBeNull();
    }

    [Fact]
    public void Find_ShouldReturnNull_WhenEndpointNameIsEmpty() =>
        KafkaConsumerEndpointLookup.Find([CreateConsumer(null, CreateEndpoint("^.*", "topic"))], "").ShouldBeNull();

    [Fact]
    public void Find_ShouldIgnoreConsumersOfOtherBrokers()
    {
        IConsumer otherConsumer = Substitute.For<IConsumer>();
        otherConsumer.EndpointsConfiguration.Returns([CreateEndpoint("topic")]);

        KafkaConsumerEndpointLookup.Find([otherConsumer], "topic").ShouldBeNull();
    }

    private static IKafkaConsumer CreateConsumer(GroupProtocol? groupProtocol, params KafkaConsumerEndpointConfiguration[] endpoints)
    {
        IKafkaConsumer consumer = Substitute.For<IKafkaConsumer>();
        consumer.Configuration.Returns(new KafkaConsumerConfiguration { GroupProtocol = groupProtocol });
        consumer.EndpointsConfiguration.Returns(endpoints);

        return consumer;
    }

    private static KafkaConsumerEndpointConfiguration CreateEndpoint(params string[] topics) =>
        CreateEndpoint(null, [.. topics.Select(topic => new TopicPartition(topic, Partition.Any))]);

    private static KafkaConsumerEndpointConfiguration CreateEndpoint(string? friendlyName, params TopicPartition[] topicPartitions) =>
        new()
        {
            FriendlyName = friendlyName,
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                [.. topicPartitions.Select(topicPartition => new TopicPartitionOffset(topicPartition, Offset.Unset))])
        };
}
