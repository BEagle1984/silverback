// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaPartitionsRevokedCallback" />.
/// </summary>
/// <param name="Partitions">
///     The partitions the consumer is currently assigned to, and the current position of the consumer on each of them.
/// </param>
/// <param name="Consumer">
///     The related consumer.
/// </param>
public sealed record KafkaPartitionsRevokedCallbackContext(IReadOnlyCollection<TopicPartitionOffset> Partitions, IKafkaConsumer Consumer);
