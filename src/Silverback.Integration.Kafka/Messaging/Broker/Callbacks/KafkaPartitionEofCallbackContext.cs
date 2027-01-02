// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaPartitionEofCallback" />.
/// </summary>
/// <param name="Partition">
///     The partition whose end has been reached.
/// </param>
/// <param name="Consumer">
///     The related consumer.
/// </param>
public sealed record KafkaPartitionEofCallbackContext(TopicPartition Partition, IKafkaConsumer Consumer);
