// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Confluent.Kafka;
using Silverback.Messaging.Configuration.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Wraps the underlying <see cref="IConsumer{TKey,TValue}" /> and handles the connection lifecycle.
/// </summary>
public interface IConfluentConsumerWrapper : IBrokerClient
{
    /// <summary>
    ///     Gets the consumer configuration.
    /// </summary>
    KafkaConsumerConfiguration Configuration { get; }

    /// <summary>
    ///     Gets the list of partitions currently assigned to this consumer.
    /// </summary>
    IReadOnlyList<TopicPartition> Assignment { get; }

    /// <summary>
    ///     Gets or sets the related consumer instance.
    /// </summary>
    KafkaConsumer Consumer { get; set; }

    /// <summary>
    ///     Gets the consumer group metadata.
    /// </summary>
    /// <returns>
    ///     The <see cref="IConsumerGroupMetadata" />.
    /// </returns>
    IConsumerGroupMetadata GetConsumerGroupMetadata();

    /// <summary>
    ///     Poll for new messages (or events). This call blocks until a <see cref="ConsumeResult{TKey,TValue}" /> is available or the
    ///     operation has been canceled.
    /// </summary>
    /// <param name="timeout">
    ///     The maximum period of time the call may block.
    /// </param>
    /// <returns>
    ///     The next <see cref="ConsumeResult{TKey,TValue}" />.
    /// </returns>
    ConsumeResult<byte[]?, byte[]?>? Consume(TimeSpan timeout);

    /// <summary>
    ///     Stores the specified offset for the specified partition. <br />
    ///     The offset will be committed (written) to the offset store according to <see cref="KafkaConsumerConfiguration.AutoCommitIntervalMs" />
    ///     or with a call to the <see cref="Commit()" /> method.
    /// </summary>
    /// <param name="topicPartitionOffset">
    ///     The offset to be stored.
    /// </param>
    void StoreOffset(TopicPartitionOffset topicPartitionOffset);

    /// <summary>
    ///     Commits the stored offsets. The partitions whose stored offset isn't greater than the last committed one known by the client are
    ///     skipped: use <see cref="Commit(IReadOnlyCollection{TopicPartitionOffset})" /> to lower a committed offset.
    /// </summary>
    /// <returns>
    ///     The result of the commit, per partition. The failures reported by Kafka are part of it, and aren't thrown: if the whole request
    ///     failed, or there was nothing to commit (<see cref="ErrorCode.Local_NoOffset" />), <c>Error</c> is set and <c>Offsets</c> can be
    ///     <c>null</c>. If only some partitions failed, <c>Error</c> is <see cref="ErrorCode.Local_Partial" />. It's empty if the offsets
    ///     commit is disabled.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    CommittedOffsets Commit();

    /// <summary>
    ///     Commits the specified offsets as they are, also if lower than the committed ones. It fails with
    ///     <see cref="ErrorCode.Local_AssignmentLost" />, without sending anything to the broker, if the client lost its member ID together
    ///     with the assignment. After the other losses (e.g. with the consumer group protocol), the broker refuses the commit.
    /// </summary>
    /// <param name="offsets">
    ///     The offsets to be committed.
    /// </param>
    /// <returns>
    ///     The result of the commit, per partition. The failures reported by Kafka are part of it, and aren't thrown: if the whole request
    ///     failed, <c>Error</c> is set and <c>Offsets</c> can be <c>null</c>. If only some partitions failed, <c>Error</c> is
    ///     <see cref="ErrorCode.Local_Partial" />. It's empty if the offsets commit is disabled.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    CommittedOffsets Commit(IReadOnlyCollection<TopicPartitionOffset> offsets);

    /// <summary>
    ///     Pauses the consumption of the specified partitions.
    /// </summary>
    /// <param name="partitions">
    ///     The list of <see cref="TopicPartition" /> to be paused.
    /// </param>
    void Pause(IEnumerable<TopicPartition> partitions);

    /// <summary>
    ///     Resumes the consumption of the specified partitions.
    /// </summary>
    /// <param name="partitions">
    ///     The list of <see cref="TopicPartition" /> to be paused.
    /// </param>
    void Resume(IEnumerable<TopicPartition> partitions);

    /// <summary>
    ///     Seeks the specified partition to the specified offset.
    /// </summary>
    /// <param name="topicPartitionOffset">
    ///     The offset.
    /// </param>
    void Seek(TopicPartitionOffset topicPartitionOffset);

    /// <summary>
    ///     Looks up the offsets for the given partitions by timestamp. The returned offset for each partition is the earliest offset for which
    ///     the timestamp is greater than or equal to the given timestamp. If the provided timestamp exceeds that of the last message in the
    ///     partition, a value of <see cref="Offset.End" /> will be returned.
    /// </summary>
    /// <remarks>
    ///     The consumer does not need to be assigned to the requested partitions.
    /// </remarks>
    /// <param name="timestampsToSearch">
    ///     The mapping from partition to the timestamp to look up.
    /// </param>
    /// <param name="timeout">
    ///     The maximum period of time the call may block.
    /// </param>
    /// <returns>
    ///     A mapping from partition to the timestamp and offset of the first message with timestamp greater than or equal to the target timestamp.
    /// </returns>
    IReadOnlyList<TopicPartitionOffset> OffsetsForTimes(IEnumerable<TopicPartitionTimestamp> timestampsToSearch, TimeSpan timeout);

    /// <summary>
    ///     Gets the position of the specified partition, i.e. the offset following the last record returned by
    ///     <see cref="Consume(TimeSpan)" />.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <returns>
    ///     The position, or <see cref="Offset.Unset" /> if no record was returned since the partition was assigned or sought.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The consumer isn't connected.
    /// </exception>
    Offset GetPosition(TopicPartition topicPartition);
}
