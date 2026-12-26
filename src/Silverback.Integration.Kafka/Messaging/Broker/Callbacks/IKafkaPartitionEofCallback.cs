// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;
using Silverback.Messaging.Configuration.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnEndOfTopicPartitionReached" /> event handler.
/// </summary>
/// <remarks>
///     The <see cref="KafkaConsumerConfiguration.EnablePartitionEof" /> must be set to <c>true</c> in the
///     <see cref="KafkaConsumerConfiguration" /> (or the <see cref="KafkaConsumerConfiguration.CatchUpMode" /> must be set), otherwise
///     the underlying library will not emit this event.
/// </remarks>
public interface IKafkaPartitionEofCallback : IBrokerClientCallback
{
    /// <summary>
    ///     Called to report that the end of a partition has been reached, meaning that it has been completely
    ///     consumed.
    /// </summary>
    /// <param name="topicPartition">
    ///     The topic partition.
    /// </param>
    /// <param name="consumer">
    ///     The related consumer.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The <see cref="KafkaConsumerConfiguration.EnablePartitionEof" /> must be set to <c>true</c> in the
    ///         <see cref="KafkaConsumerConfiguration" /> (or the <see cref="KafkaConsumerConfiguration.CatchUpMode" /> must be set),
    ///         otherwise the underlying library will not emit this event.
    ///     </para>
    ///     <para>
    ///         It can be called again for the same end, for example after the partition is sought, or paused and resumed. If the partitions
    ///         are processed together, a retry or a seek of one of them can cause it for the others too.
    ///     </para>
    /// </remarks>
    void OnEndOfTopicPartitionReached(TopicPartition topicPartition, IKafkaConsumer consumer);
}
