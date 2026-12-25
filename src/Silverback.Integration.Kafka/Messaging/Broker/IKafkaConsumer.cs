// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;

namespace Silverback.Messaging.Broker;

/// <inheritdoc cref="IConsumer" />
public interface IKafkaConsumer : IConsumer
{
    /// <inheritdoc cref="Consumer{TIdentifier}.Client" />
    new IConfluentConsumerWrapper Client { get; }

    /// <summary>
    ///     Gets the consumer configuration.
    /// </summary>
    KafkaConsumerConfiguration Configuration { get; }

    /// <inheritdoc cref="Consumer{TIdentifier}.EndpointsConfiguration" />
    new IReadOnlyCollection<KafkaConsumerEndpointConfiguration> EndpointsConfiguration { get; }

    /// <summary>
    ///     Pauses the consumption of the specified partitions.
    /// </summary>
    /// <remarks>
    ///     The consumer pauses a partition itself while rolling back its processing (for example to retry a failed message) and
    ///     resumes it once sought back to the first message to be processed again: this also resumes a partition that was paused
    ///     through this method before the rollback. A partition paused during the rollback stays paused instead, and the failed message is
    ///     retried only after <see cref="Resume" />, unless another message or the end of the partition is received
    ///     in the meantime.
    /// </remarks>
    /// <param name="partitions">
    ///     The list of <see cref="TopicPartition" /> to be paused.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    void Pause(IEnumerable<TopicPartition> partitions);

    /// <summary>
    ///     Resumes the consumption of the specified partitions.
    /// </summary>
    /// <param name="partitions">
    ///     The list of <see cref="TopicPartition" /> to be paused.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    void Resume(IEnumerable<TopicPartition> partitions);

    /// <summary>
    ///     Seeks the specified partition to the specified offset.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The new position also becomes the position from which the partition is consumed again when the consumer is restarted and,
    ///         if the partitions are processed together (see <see cref="KafkaConsumerConfiguration.ProcessPartitionsIndependently" />), when
    ///         the processing is rolled back. The records already fetched before the seek may still be processed.
    ///     </para>
    ///     <para>
    ///         Seeking back while a chunked message is being received commits the chunks already received once the message starts again from
    ///         its first chunk. If the consumer is restarted before the message is complete, that message is lost.
    ///     </para>
    /// </remarks>
    /// <param name="topicPartitionOffset">
    ///     The offset.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    void Seek(TopicPartitionOffset topicPartitionOffset);

    /// <summary>
    ///     Looks up the offsets for the given partitions by timestamp. The returned offset for each partition is the earliest offset for which
    ///     the timestamp is greater than or equal to the given timestamp. If the provided timestamp exceeds that of the last message in the
    ///     partition, a value of <see cref="Offset.End" /> will be returned.
    /// </summary>
    /// <remarks>
    ///     The consumer does not need to be assigned to the requested partitions.
    /// </remarks>
    /// <param name="topicPartitionTimestamps">
    ///     The mapping from partition to the timestamp to look up.
    /// </param>
    /// <param name="timeout">
    ///     The maximum period of time the call may block.
    /// </param>
    /// <returns>
    ///     A mapping from partition to the timestamp and offset of the first message with timestamp greater than or equal to the target timestamp.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    IReadOnlyList<TopicPartitionOffset> GetOffsetsForTimestamps(IEnumerable<TopicPartitionTimestamp> topicPartitionTimestamps, TimeSpan timeout);

    /// <summary>
    ///     Waits until the consumer is caught up, meaning that every partition assigned to it reached its end and all its messages are
    ///     processed (see <see cref="KafkaConsumerConfiguration.CatchUpMode" />).
    /// </summary>
    /// <remarks>
    ///     The task completes before the <see cref="Callbacks.IKafkaConsumerCaughtUpCallback" /> is invoked. Once the consumer is caught
    ///     up, the returned task completes right away until a reconnect starts a new catch-up.
    /// </remarks>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> used to cancel the wait.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The catch-up isn't enabled (see <see cref="KafkaConsumerConfiguration.CatchUpMode" />).
    /// </exception>
    Task WaitUntilCaughtUpAsync(CancellationToken cancellationToken = default);
}
