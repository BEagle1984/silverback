// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class ConsumerEndpointLookupTests
{
    private readonly IConsumer _friendlyNameConsumer =
        CreateConsumer(new TestConsumerEndpointConfiguration("other1") { FriendlyName = "orders" });

    private readonly IConsumer _rawNameConsumer = CreateConsumer(new TestConsumerEndpointConfiguration("orders"));

    private readonly IConsumer _topicConsumer = CreateConsumer(new TestConsumerEndpointConfiguration("other2", "orders"));

    private readonly IConsumer _patternConsumer = CreateConsumer(new TestConsumerEndpointConfiguration("ord*"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Find_ShouldPreferFriendlyNameThenRawNameThenTopicThenPattern(bool bestMatchFirst)
    {
        List<IConsumer> consumers = [_friendlyNameConsumer, _rawNameConsumer, _topicConsumer, _patternConsumer];

        while (consumers.Count > 0)
        {
            IEnumerable<IConsumer> orderedConsumers = bestMatchFirst ? consumers : consumers.AsEnumerable().Reverse();

            Find(orderedConsumers, "orders").ShouldNotBeNull().Consumer.ShouldBeSameAs(consumers[0]);

            consumers.RemoveAt(0);
        }
    }

    [Fact]
    public void Find_ShouldReturnMatchingEndpointWithoutTopic_WhenNameMatches()
    {
        TestConsumerEndpointConfiguration namedEndpoint = new("topic1", "topic2") { FriendlyName = "named" };
        IConsumer consumer = CreateConsumer(new TestConsumerEndpointConfiguration("topic3"), namedEndpoint);

        foreach (string endpointName in new[] { "named", "topic1,topic2" })
        {
            ConsumerEndpointMatch<IConsumer, TestConsumerEndpointConfiguration> match = Find([consumer], endpointName).ShouldNotBeNull();

            match.Consumer.ShouldBeSameAs(consumer);
            match.EndpointConfiguration.ShouldBeSameAs(namedEndpoint);
            match.Topic.ShouldBeNull();
        }
    }

    [Theory]
    [InlineData("topic2", 1)]
    [InlineData("orders-eu", 2)]
    public void Find_ShouldReturnMatchingEndpointWithTopic_WhenTopicMatches(string topic, int expectedEndpointIndex)
    {
        TestConsumerEndpointConfiguration[] endpoints =
        [
            new("topic3"),
            new("topic1", "topic2"),
            new("orders-*", "topic4")
        ];

        ConsumerEndpointMatch<IConsumer, TestConsumerEndpointConfiguration> match = Find([CreateConsumer(endpoints)], topic).ShouldNotBeNull();

        match.EndpointConfiguration.ShouldBeSameAs(endpoints[expectedEndpointIndex]);
        match.Topic.ShouldBe(topic);
    }

    [Fact]
    public void Find_ShouldUseTopicInsteadOfEndpointName_WhenNoNameMatches()
    {
        ConsumerEndpointMatch<IConsumer, TestConsumerEndpointConfiguration> match =
            Find([_patternConsumer, _topicConsumer], "prefix/orders", "orders").ShouldNotBeNull();

        match.Consumer.ShouldBeSameAs(_topicConsumer);
        match.Topic.ShouldBe("orders");
    }

    [Fact]
    public void Find_ShouldReturnNull_WhenNothingMatches()
    {
        Find([_friendlyNameConsumer, _rawNameConsumer, _topicConsumer, _patternConsumer], "nothing").ShouldBeNull();
        Find([], "orders").ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindByName_ShouldPreferFriendlyNameOverRawName(bool friendlyNameFirst)
    {
        IConsumer[] consumers = friendlyNameFirst
            ? [_friendlyNameConsumer, _rawNameConsumer]
            : [_rawNameConsumer, _friendlyNameConsumer];

        ConsumerEndpointMatch<IConsumer, ConsumerEndpointConfiguration> match =
            ConsumerEndpointLookup.FindByName(consumers, "orders").ShouldNotBeNull();

        match.Consumer.ShouldBeSameAs(_friendlyNameConsumer);
        match.Topic.ShouldBeNull();
    }

    [Fact]
    public void FindByName_ShouldReturnNull_WhenOnlyTopicOrPatternMatches() =>
        ConsumerEndpointLookup.FindByName([_topicConsumer, _patternConsumer], "orders").ShouldBeNull();

    private static IConsumer CreateConsumer(params TestConsumerEndpointConfiguration[] endpoints)
    {
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.EndpointsConfiguration.Returns(endpoints);

        return consumer;
    }

    private static ConsumerEndpointMatch<IConsumer, TestConsumerEndpointConfiguration>? Find(
        IEnumerable<IConsumer> consumers,
        string endpointName,
        string? topic = null) =>
        ConsumerEndpointLookup.Find(
            consumers,
            consumer => consumer.EndpointsConfiguration.Cast<TestConsumerEndpointConfiguration>(),
            endpointName,
            topic ?? endpointName,
            (endpoint, topicName) => endpoint.TopicNames.Contains(topicName),
            (_, endpoint, topicName) => endpoint.TopicNames.Any(subscribedTopic =>
                subscribedTopic.EndsWith('*') && topicName.StartsWith(subscribedTopic[..^1], StringComparison.Ordinal)));
}
