// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Silverback.Messaging.Configuration.Mqtt;

namespace Silverback.Messaging.Broker.Mqtt;

internal static class MqttConsumerEndpointLookup
{
    // The '$share/{group}/' prefix is ignored, since it isn't part of the topic
    public static ConsumerEndpointMatch<MqttConsumer, MqttConsumerEndpointConfiguration>? Find(
        IEnumerable<IConsumer> consumers,
        string endpointName) =>
        ConsumerEndpointLookup.Find(
            consumers.OfType<MqttConsumer>(),
            consumer => consumer.EndpointsConfiguration,
            endpointName,
            ParsedTopic.RemoveSharedSubscriptionPrefix(endpointName),
            IsSubscribed,
            (_, endpointConfiguration, topic) => IsMatchingPattern(endpointConfiguration, topic));

    // A wildcard filter or an empty string (e.g. from an incomplete '$share/{group}') can't be a topic name, so they aren't matched
    // against the filters
    public static bool IsMatchingPattern(MqttConsumerEndpointConfiguration endpointConfiguration, string topic) =>
        topic.Length > 0 &&
        !ParsedTopic.IsWildcardFilter(topic) &&
        endpointConfiguration.Topics.Any(subscribedTopic =>
            ParsedTopic.IsWildcardFilter(subscribedTopic) && new ParsedTopic(subscribedTopic).IsMatch(topic));

    private static bool IsSubscribed(MqttConsumerEndpointConfiguration endpointConfiguration, string topic) =>
        endpointConfiguration.Topics.Any(subscribedTopic => ParsedTopic.RemoveSharedSubscriptionPrefix(subscribedTopic) == topic);
}
