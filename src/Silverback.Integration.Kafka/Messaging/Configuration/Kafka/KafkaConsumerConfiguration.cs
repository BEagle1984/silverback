// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Silverback.Collections;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;

namespace Silverback.Messaging.Configuration.Kafka;

/// <summary>
///     Wraps the <see cref="Confluent.Kafka.ConsumerConfig" /> adding the Silverback specific settings.
/// </summary>
public sealed partial record KafkaConsumerConfiguration : KafkaClientConfiguration<ConsumerConfig>
{
    internal const string UnsetGroupId = "not-set";

    /// <summary>
    ///     Gets the client group id. All clients sharing the same group id belong to the same group. The default is <c>null</c>
    ///     (which will internally be replaced with <c>"not-set"</c> since the underlying library requires a value).
    /// </summary>
    public string? GroupId { get; init; }

    /// <summary>
    ///     Gets a value indicating whether the offsets must be committed. The default is <c>true</c>.
    /// </summary>
    public bool CommitOffsets
    {
        get;
        init
        {
            field = value;

            if (!value)
            {
                EnableAutoCommit = false;
                CommitOffsetEach = null;
            }
        }
    } = true;

    /// <summary>
    ///     Gets the settings for the <see cref="IKafkaOffsetStore" /> to be used to store the offsets. The stored offsets will be used during
    ///     the partitions assignment to determine the starting offset and ensure that each message is consumed only once.
    /// </summary>
    public KafkaOffsetStoreSettings? ClientSideOffsetStore { get; init; }

    /// <summary>
    ///     Gets a value indicating whether the offsets must be automatically and periodically committed in the background.<br />
    ///     Note: setting this to false does not prevent the consumer from fetching previously committed start offsets. To circumvent this
    ///     behaviour set specific start offsets per partition in the call to assign(). The default is <c>true</c>.
    /// </summary>
    public bool EnableAutoCommit { get; init; } = true;

    /// <summary>
    ///     Gets the number of messages to be processed before committing the offset to the server. The most reliable level is 1.
    /// </summary>
    /// <remarks>
    ///     A sequence, such as a batch or a chunked message, counts as a single message.<br />
    ///     The offsets are committed in the background, without delaying the processing, and the commits requested during another one are
    ///     merged. As with automatic commits, Kafka commit failures are logged without interrupting consumption or invoking message error
    ///     policies. Uncommitted messages may be processed again after a crash, a restart or a rebalance.
    /// </remarks>
    public int? CommitOffsetEach { get; init; }

    /// <summary>
    ///     Gets a value indicating whether the consumer should commit the consumed offsets in the same transaction of the produced
    ///     messages. The default is <c>false</c>.
    /// </summary>
    public bool SendOffsetsToTransaction
    {
        get;
        init
        {
            field = value;

            if (value)
                CommitOffsets = false;
        }
    }

    /// <summary>
    ///     Gets a value indicating whether the consumer has to be automatically recycled when a <see cref="KafkaException" />
    ///     is thrown while polling/consuming or an issues is detected (e.g. a poll timeout is reported). The default is <c>true</c>.
    /// </summary>
    /// <remarks>
    ///     Regardless of this setting, the client reconnects when it can't resume reading its partitions otherwise, e.g. when a lost partition
    ///     is assigned again while its messages are still being processed (with a client-side offset store), or when the consumer is started
    ///     again after a partitions callback failed while it was being stopped.
    /// </remarks>
    public bool EnableAutoRecovery { get; init; } = true;

    /// <summary>
    ///     Gets a value indicating whether the partitions must be processed independently.
    ///     When <c>true</c> a stream will be published per each partition and the sequences (<see cref="ChunkSequence" />,
    ///     <see cref="BatchSequence" />, ...) cannot span across the partitions.
    ///     The default is <c>true</c>.
    /// </summary>
    /// <remarks>
    ///     Setting this value to <c>false</c> implicitly sets the <see cref="MaxDegreeOfParallelism" /> to 1. All the endpoints must then
    ///     use the same batch settings, since the batches can also span across the endpoints, and a streaming endpoint must be the only
    ///     endpoint of the consumer. The chunked messages are then collected in memory and processed once complete, instead of being
    ///     streamed to the subscriber while their chunks are received.
    /// </remarks>
    public bool ProcessPartitionsIndependently
    {
        get;
        init
        {
            field = value;

            if (!value)
                MaxDegreeOfParallelism = 1;
        }
    } = true;

    /// <summary>
    ///     Gets the maximum number of incoming message that can be processed concurrently. Up to a
    ///     message per each subscribed partition can be processed in parallel when processing them independently.
    ///     The default is 100.
    /// </summary>
    public int MaxDegreeOfParallelism { get; init; } = 100;

    /// <summary>
    ///     Gets the maximum number of messages to be consumed and enqueued waiting to be processed.
    ///     When <see cref="ProcessPartitionsIndependently" /> is set to <c>true</c> (default) the limit will be applied per partition.
    ///     The default is 50.
    /// </summary>
    public int BackpressureLimit { get; init; } = 50;

    /// <summary>
    ///     Gets the timeout to wait for the metadata to be retrieved from the broker. The default is 30 seconds.
    /// </summary>
    public TimeSpan GetMetadataTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Gets the timeout to wait for the consumer to poll for new messages before initiating a new poll. The default is 500 milliseconds.
    /// </summary>
    public TimeSpan PollingTimeout { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    ///     Gets the maximum time to wait for a message to be consumed before the consumer is considered stale. A stale consumer is
    ///     automatically restarted.
    ///     The default is <c>null</c>, which means that the consumer is never considered stale and is never restarted.
    /// </summary>
    public TimeSpan? StallDetectionThreshold { get; init; }

    /// <summary>
    ///     Gets a value specifying whether the consumer has to catch up with its assigned partitions, notifying once each of them reached
    ///     its end and all its messages are processed (see <see cref="Kafka.CatchUpMode" />), and what to do afterward. The default is
    ///     <see cref="Kafka.CatchUpMode.None" />.
    /// </summary>
    /// <remarks>
    ///     The catch-up relies on the end of partition events, which are enabled regardless of <c>EnablePartitionEof</c>. With a
    ///     consumer group, the consumer is caught up only once at least one partition is assigned to it.
    /// </remarks>
    public CatchUpMode CatchUpMode { get; init; }

    /// <summary>
    ///     Gets the configured endpoints.
    /// </summary>
    public IValueReadOnlyCollection<KafkaConsumerEndpointConfiguration> Endpoints
    {
        get;
        init
        {
            field = value;
            IsStaticAssignment = field is { Count: >= 1 } && field.First().IsStaticAssignment;
        }
    } = ValueReadOnlyCollection.Empty<KafkaConsumerEndpointConfiguration>();

    /// <summary>
    ///     Gets a value indicating whether the consumer is configured with a static partition assignment.
    /// </summary>
    internal bool IsStaticAssignment { get; private set; }

    /// <summary>
    ///     Gets the callbacks registered for this consumer.
    /// </summary>
    internal IValueReadOnlyCollection<BrokerCallbackRegistration> Callbacks { get; init; } =
        ValueReadOnlyCollection.Empty<BrokerCallbackRegistration>();

    /// <inheritdoc cref="IValidatableSettings.Validate" />
    public override void Validate()
    {
        base.Validate();

        ValidateEndpoints();

        CheckDuplicateTopics();

        if (string.IsNullOrEmpty(GroupId))
            CheckGroupIdRequirements();

        ValidateCommitStrategy();

        if (MaxDegreeOfParallelism < 1)
            throw new BrokerConfigurationException($"{nameof(MaxDegreeOfParallelism)} must be greater than or equal to 1.");

        if (MaxDegreeOfParallelism > 1 && !ProcessPartitionsIndependently)
            throw new BrokerConfigurationException($"{nameof(MaxDegreeOfParallelism)} cannot be greater than 1 when {nameof(ProcessPartitionsIndependently)} is false.");

        if (BackpressureLimit < 1)
            throw new BrokerConfigurationException($"{nameof(BackpressureLimit)} must be greater than or equal to 1.");

        if (GetMetadataTimeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(GetMetadataTimeout)} must be greater than zero.");

        if (PollingTimeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(PollingTimeout)} must be greater than zero.");

        if (StallDetectionThreshold <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(StallDetectionThreshold)} must be greater than zero.");

        if (!ProcessPartitionsIndependently)
            ValidateSharedSequences();
    }

    internal override ConsumerConfig ToConfluentConfig()
    {
        ConsumerConfig confluentConfig = MapCore();

        confluentConfig.GroupId = string.IsNullOrEmpty(GroupId) ? UnsetGroupId : GroupId;
        confluentConfig.EnableAutoCommit = EnableAutoCommit;

        if (CatchUpMode != CatchUpMode.None)
            confluentConfig.EnablePartitionEof = true;

        // This property is not exposed and hardcoded: the offsets will be explicitly stored only after successful processing
        confluentConfig.EnableAutoOffsetStore = false;

        return confluentConfig;
    }

    private void ValidateEndpoints()
    {
        if (Endpoints == null || Endpoints.Count == 0)
            throw new BrokerConfigurationException("At least one endpoint is required.");

        Endpoints.ForEach(endpoint => endpoint.Validate());

        if (Endpoints.Any(endpoint => endpoint.IsStaticAssignment) && Endpoints.Any(endpoint => !endpoint.IsStaticAssignment))
            throw new BrokerConfigurationException("Cannot mix static partition assignments and subscriptions in the same consumer.");
    }

    private void CheckDuplicateTopics()
    {
        static IEnumerable<string> GetDistinctTopicNames(KafkaConsumerEndpointConfiguration endpoint) =>
            endpoint.TopicPartitions.Select(topicPartition => topicPartition.Topic).Distinct();

        List<string> topics = [.. Endpoints.SelectMany(GetDistinctTopicNames)];

        if (topics.Count != topics.Distinct().Count())
            throw new BrokerConfigurationException("Cannot connect to the same topic in different endpoints in the same consumer.");
    }

    // All the partitions share the same channel and sequence store, so a batch can contain the messages from different endpoints
    private void ValidateSharedSequences()
    {
        if (Endpoints.Select(endpoint => endpoint.Batch).Distinct().Skip(1).Any())
        {
            throw new BrokerConfigurationException(
                $"All endpoints must use the same batch settings when {nameof(ProcessPartitionsIndependently)} is false. " +
                "Use separate consumers for the endpoints with different batch settings.");
        }

        // The stream would be shared with the other streaming endpoints and aborted when a message from another endpoint is rolled back
        if (Endpoints.Count > 1 && Endpoints.Any(endpoint => endpoint.AllowStreaming))
        {
            throw new BrokerConfigurationException(
                $"A streaming endpoint must be the only endpoint of the consumer when {nameof(ProcessPartitionsIndependently)} is false. " +
                "Use separate consumers for the other endpoints.");
        }
    }

    private void CheckGroupIdRequirements()
    {
        if (!IsStaticAssignment)
        {
            throw new BrokerConfigurationException(
                $"{nameof(GroupId)} is required when the partitions are assigned dynamically. " +
                $"Specify the partitions to consume explicitly, or set {nameof(GroupId)}.");
        }

        if (CommitOffsets)
        {
            throw new BrokerConfigurationException(
                $"{nameof(GroupId)} is required when {nameof(CommitOffsets)} is true. " +
                $"Set {nameof(CommitOffsets)} to false, or set {nameof(GroupId)}.");
        }

        if (ClientSideOffsetStore != null)
            throw new BrokerConfigurationException($"{nameof(GroupId)} is required when {nameof(ClientSideOffsetStore)} is set.");
    }

    private void ValidateCommitStrategy()
    {
        if (CommitOffsets)
        {
            if (EnableAutoCommit && CommitOffsetEach != null)
                throw new BrokerConfigurationException($"{nameof(CommitOffsetEach)} cannot be used when {nameof(EnableAutoCommit)} is true. Set {nameof(EnableAutoCommit)} to false.");

            if (!EnableAutoCommit && CommitOffsetEach is null or < 1)
                throw new BrokerConfigurationException($"{nameof(CommitOffsetEach)} must be greater than or equal to 1 when {nameof(EnableAutoCommit)} is false.");

            if (SendOffsetsToTransaction)
                throw new BrokerConfigurationException($"{nameof(SendOffsetsToTransaction)} and {nameof(CommitOffsets)} cannot both be true.");
        }
        else
        {
            if (EnableAutoCommit || CommitOffsetEach != null)
            {
                throw new BrokerConfigurationException(
                    $"{nameof(EnableAutoCommit)} and {nameof(CommitOffsetEach)} cannot be used when {nameof(CommitOffsets)} is false. " +
                    $"Set {nameof(EnableAutoCommit)} to false and {nameof(CommitOffsetEach)} to null, or set {nameof(CommitOffsets)} to true.");
            }
        }
    }
}
