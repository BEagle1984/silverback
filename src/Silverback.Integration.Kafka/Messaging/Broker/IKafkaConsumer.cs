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
    ///     A partition stays paused until <see cref="Resume" /> is called or the client is reconnected, also if the consumer is stopped and
    ///     started, if the partition is sought or if a message has to be consumed again (e.g. to retry it): in these cases, its messages are
    ///     consumed only once it's resumed. The messages already fetched when the partition is paused are still processed.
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
    /// <remarks>
    ///     If a partition is being restarted (e.g. by <see cref="Seek" /> or to retry a message), its messages are consumed as soon as the
    ///     messages being processed are completed.
    /// </remarks>
    /// <param name="partitions">
    ///     The list of <see cref="TopicPartition" /> to be resumed.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    void Resume(IEnumerable<TopicPartition> partitions);

    /// <summary>
    ///     Seeks the specified partition to the specified offset, which is consumed next.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The messages already fetched are dropped and the processing in progress is canceled, via the <see cref="CancellationToken" />
    ///         of the subscribers. The partition is consumed from the new position once they returned, unless it's paused. The method doesn't
    ///         wait for it and can therefore be called by a subscriber as well, also of the same partition. The callbacks registered on the
    ///         token might still be running when the method returns, or even when the consumer is stopped afterwards. A message that was
    ///         about to be passed to its subscriber can still reach it, with its token already canceled.
    ///     </para>
    ///     <para>
    ///         A single message that is processed successfully anyway is committed, and so is the message of a stream if its subscriber
    ///         completes it and asks for the next one. The batches and the chunked messages that aren't completed yet aren't: they are
    ///         consumed again only if they follow the new position.
    ///     </para>
    ///     <para>
    ///         If the consumer is stopped, the new position is used by the next start. If the client reconnects or the partition is reassigned
    ///         instead, the partition is consumed from the committed offset or, with a static assignment, from the configured one. A seek
    ///         alone doesn't change the committed offset. After seeking back, it's lowered by the first commit that includes a message of the
    ///         partition processed since then. With the auto-commit, that's only when the client disconnects or the partition is revoked: if
    ///         the application crashes, or the partition is lost, before the messages up to the previous committed offset are processed
    ///         again, the rest of them is skipped. With <see cref="KafkaConsumerConfiguration.CommitOffsetEach" />, the next commit already
    ///         lowers it: the lower the value, the shorter that time. With a client side offset store, the partition is consumed from after
    ///         the last stored offset instead, once a message was processed after the seek, but never from before the configured offset.
    ///     </para>
    ///     <para>
    ///         If the partitions are processed together (see <see cref="KafkaConsumerConfiguration.ProcessPartitionsIndependently" />), the
    ///         processing of all of them is canceled. The other partitions are consumed again from their first uncommitted message.
    ///     </para>
    ///     <para>
    ///         <see cref="Offset.Beginning" />, <see cref="Offset.End" /> and the offsets relative to the end are looked up by the client in
    ///         the background. The messages produced before the broker responded can be skipped, if seeking to the end. The lookup starts
    ///         over, half a second later, if the partition is paused and resumed, or sought again, or if the partitions are rebalanced, in the
    ///         meantime: another seek can then be overridden.
    ///     </para>
    /// </remarks>
    /// <param name="topicPartitionOffset">
    ///     The partition and the offset, which can also be <see cref="Offset.Beginning" />, <see cref="Offset.End" /> or relative to the end
    ///     (less than or equal to -2000, e.g. -2005 for the fifth last message).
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
    ///     processed (see <see cref="CatchUpMode" />).
    /// </summary>
    /// <remarks>
    ///     The task completes before the <see cref="Callbacks.IKafkaConsumerCaughtUpCallback" /> is invoked. Once the consumer is caught
    ///     up, the returned task completes right away until a reconnect starts a new catch-up. A subscriber must not await it for its
    ///     own consumer, which is still processing the message.
    ///     <para>
    ///         The task doesn't complete while the consumer is stopped, for example because of a failed message. Limit the wait with the
    ///         <paramref name="cancellationToken" />, especially in an <see cref="Callbacks.IBrokerClientsConnectedCallback" />, since
    ///         <see cref="IBrokerClientsConnector.DisconnectAsync" /> and the application shutdown wait for it.
    ///     </para>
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
