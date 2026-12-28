// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnPartitionsRevoked" /> event handler.
/// </summary>
public interface IKafkaPartitionsRevokedCallback : IBrokerClientCallback
{
    /// <summary>
    ///     Called immediately prior to a group partition assignment being revoked, or when it was lost (e.g. after a session timeout).
    /// </summary>
    /// <remarks>
    ///     No message of the revoked partitions is being processed anymore. When the partitions are lost, their messages might still be being
    ///     processed instead, and their offsets aren't committed. The arguments don't tell the two cases apart.
    /// </remarks>
    /// <param name="topicPartitionsOffset">
    ///     A collection of <see cref="TopicPartitionOffset" /> representing the set of partitions the consumer
    ///     is currently assigned to, and the current position of the consumer on each of these partitions.
    /// </param>
    /// <param name="consumer">
    ///     The related consumer instance.
    /// </param>
    void OnPartitionsRevoked(IReadOnlyCollection<TopicPartitionOffset> topicPartitionsOffset, IKafkaConsumer consumer);
}
