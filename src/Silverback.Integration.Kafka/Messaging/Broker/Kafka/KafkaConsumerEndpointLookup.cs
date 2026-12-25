// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Silverback.Messaging.Configuration.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

internal static class KafkaConsumerEndpointLookup
{
    public static ConsumerEndpointMatch<IKafkaConsumer, KafkaConsumerEndpointConfiguration>? Find(
        IEnumerable<IConsumer> consumers,
        string endpointName) =>
        ConsumerEndpointLookup.Find(
            consumers.OfType<IKafkaConsumer>(),
            consumer => consumer.EndpointsConfiguration,
            endpointName,
            endpointName,
            IsSubscribed,
            IsMatchingPattern);

    // A pattern or an empty string can't be a topic name, so they aren't matched against the patterns
    public static bool IsMatchingPattern(
        IKafkaConsumer consumer,
        KafkaConsumerEndpointConfiguration endpointConfiguration,
        string topic) =>
        topic.Length > 0 &&
        !KafkaTopicPattern.IsPattern(topic) &&
        endpointConfiguration.TopicPartitions.Any(topicPartition =>
            KafkaTopicPattern.IsPattern(topicPartition.Topic) &&
            KafkaTopicPattern.IsMatch(
                topicPartition.Topic,
                topic,
                KafkaTopicPattern.IsFullMatchRequired(consumer.Configuration.GroupProtocol)));

    private static bool IsSubscribed(KafkaConsumerEndpointConfiguration endpointConfiguration, string topic) =>
        endpointConfiguration.TopicPartitions.Any(topicPartition => topicPartition.Topic == topic);
}
