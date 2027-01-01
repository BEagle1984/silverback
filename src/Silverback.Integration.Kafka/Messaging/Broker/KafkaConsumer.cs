// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <inheritdoc cref="Consumer{TIdentifier}" />
public class KafkaConsumer : Consumer<KafkaOffset>, IKafkaConsumer, ICumulativeCommitConsumer, IChunkAssemblingConsumer
{
    // Like in librdkafka, -2000 is the end of the partition and -2005 the fifth last offset
    private const long EndRelativeOffsetsBase = -2000;

    private readonly IKafkaOffsetStoreFactory _offsetStoreFactory;

    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker;

    private readonly ISilverbackLogger<KafkaConsumer> _logger;

    private readonly ConsumerChannelsManager _channelsManager;

    private readonly ConsumeLoopHandler _consumeLoopHandler;

    private readonly KafkaConsumerEndpointsCache _endpointsCache;

    // The only source of the offsets to be committed, stored, sent to a transaction or sought by a restart
    private readonly PartitionPositions _positions = new();

    private readonly CatchUpTracker _catchUp;

    private readonly System.Threading.Lock _assignmentLock = new(); // serializes partition state transitions and updates to the commit counter

    // Not the opposite of the assigned ones: with the eager protocol, a failed rebalance callback empties the assignment, while the messages of
    // the partitions that weren't revoked can still be committed and rolled back
    private readonly HashSet<TopicPartition> _revokedPartitions = [];

    // The partitions assigned to the native consumer, remembered from the rebalance callbacks (or from the connection, if static) also
    // while the consumer isn't started. The native assignment isn't read instead, since it only changes after the callback returns: it
    // misses the partitions being assigned and still lists the ones being revoked.
    private readonly HashSet<TopicPartition> _assignedPartitions = [];

    // The offsets sought since the current Consume was called, either by the channels started in the meantime or to move the position (see
    // MovePositionCore). They're kept while the consumer is stopping (see PrepareToPoll).
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _restartOffsets = [];

    // The ends of partition returned while the position isn't known, because the client is looking it up in the background, until a channel can
    // take them. They aren't reported again like the others, since both pausing and seeking the partition would start the lookup over, and
    // skip the records produced in the meantime. Also the ends that the client doesn't report, because the partition was paused when a later
    // record was polled (see TryLeaveRecordPastEndCore).
    private readonly Dictionary<TopicPartition, ConsumeResult<byte[]?, byte[]?>> _heldResults = [];

    private readonly PartitionPauses _pauses;

    private readonly OffsetsCommitter _committer;

    // Whether the client must reconnect before the assignment is read. Guarded by the assignment lock. The request alone isn't
    // enough: a stop supersedes it, and the consumer can then be started again with the same connection.
    private bool _mustReconnect;

    private Task _channelsStopping = Task.CompletedTask;

    private int _messagesSinceCommit;

    private bool _isDisposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="KafkaConsumer" /> class.
    /// </summary>
    /// <param name="name">
    ///     The consumer identifier. Must not be empty.
    /// </param>
    /// <param name="client">
    ///     The <see cref="IConfluentConsumerWrapper" /> to be used.
    /// </param>
    /// <param name="configuration">
    ///     The <see cref="KafkaConsumerConfiguration" />.
    /// </param>
    /// <param name="behaviorsProvider">
    ///     The <see cref="IBrokerBehaviorsProvider{TBehavior}" />.
    /// </param>
    /// <param name="callbacksInvoker">
    ///     The <see cref="IBrokerClientCallbacksInvoker" />.
    /// </param>
    /// <param name="offsetStoreFactory">
    ///     The <see cref="IKafkaOffsetStoreFactory" />.
    /// </param>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" /> to be used to resolve the necessary services.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger{TCategoryName}" />.
    /// </param>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Disposed in base class.")]
    public KafkaConsumer(
        string name,
        IConfluentConsumerWrapper client,
        KafkaConsumerConfiguration configuration,
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider,
        IBrokerClientCallbacksInvoker callbacksInvoker,
        IKafkaOffsetStoreFactory offsetStoreFactory,
        IServiceProvider serviceProvider,
        ISilverbackLogger<KafkaConsumer> logger)
        : base(
            name,
            client,
            Check.NotNull(configuration).Endpoints,
            behaviorsProvider,
            serviceProvider,
            logger)
    {
        Client = Check.NotNull(client);
        Configuration = Check.NotNull(configuration);

        _offsetStoreFactory = Check.NotNull(offsetStoreFactory);
        _callbacksInvoker = Check.NotNull(callbacksInvoker);
        _logger = Check.NotNull(logger);

        _pauses = new PartitionPauses(client);
        _catchUp = new CatchUpTracker(configuration.CatchUpMode, configuration.IsStaticAssignment);
        _committer = new OffsetsCommitter(this, callbacksInvoker, _assignmentLock, logger);
        _channelsManager = new ConsumerChannelsManager(this, callbacksInvoker, logger);
        _consumeLoopHandler = new ConsumeLoopHandler(this, _logger);

        _endpointsCache = new KafkaConsumerEndpointsCache(configuration);

        Client.Consumer = this;
        Client.Initializing.AddHandler(OnClientConnectingAsync);
        Client.Initialized.AddHandler(OnClientConnectedAsync);
    }

    /// <inheritdoc cref="IKafkaConsumer.Client" />
    public new IConfluentConsumerWrapper Client { get; }

    /// <inheritdoc cref="IKafkaConsumer.Configuration" />
    public KafkaConsumerConfiguration Configuration { get; }

    /// <inheritdoc cref="Consumer{TIdentifier}.EndpointsConfiguration" />
    public new IReadOnlyCollection<KafkaConsumerEndpointConfiguration> EndpointsConfiguration => Configuration.Endpoints;

    /// <inheritdoc cref="IChunkAssemblingConsumer.AlwaysBuffersChunks" />
    bool IChunkAssemblingConsumer.AlwaysBuffersChunks => !Configuration.ProcessPartitionsIndependently;

    // The consumer group protocol (KIP-848) is always cooperative
    internal bool IsCooperative =>
        Configuration.GroupProtocol == GroupProtocol.Consumer ||
        Configuration.PartitionAssignmentStrategy == PartitionAssignmentStrategy.CooperativeSticky;

    /// <inheritdoc cref="IChunkAssemblingConsumer.GetChunkedMessageKey" />
    ChunkedMessageKey? IChunkAssemblingConsumer.GetChunkedMessageKey(IInboundEnvelope envelope)
    {
        TopicPartition topicPartition = ((KafkaOffset)envelope.BrokerMessageIdentifier).TopicPartition;

        return new ChunkedMessageKey(
            $"{topicPartition.Topic}[{topicPartition.Partition.Value}]",
            envelope.Headers.GetValue(DefaultMessageHeaders.MessageKey));
    }

    /// <inheritdoc cref="IChunkAssemblingConsumer.GroupChunks" />
    IReadOnlyCollection<IBrokerMessageIdentifier> IChunkAssemblingConsumer.GroupChunks(
        IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers)
    {
        KafkaOffset lastOffset = (KafkaOffset)brokerMessageIdentifiers.Last();

        // The first one identifies the message, also when it's added to a sequence
        ((KafkaOffset)brokerMessageIdentifiers.First()).LastChunkOffset = lastOffset.Offset;

        return [lastOffset];
    }

    /// <inheritdoc cref="IKafkaConsumer.Pause" />
    public void Pause(IEnumerable<TopicPartition> partitions)
    {
        Check.NotNull(partitions);

        lock (_assignmentLock)
        {
            ThrowIfNotConnected();
            _pauses.Pause(partitions, PauseReasons.User);
        }
    }

    /// <inheritdoc cref="IKafkaConsumer.Resume" />
    public void Resume(IEnumerable<TopicPartition> partitions)
    {
        Check.NotNull(partitions);

        lock (_assignmentLock)
        {
            ThrowIfNotConnected();

            TopicPartition[] resumedPartitions = [.. partitions.Distinct()];

            // Before resuming them, because the client can fail for some of the partitions only
            resumedPartitions.ForEach(_catchUp.OnResumed);

            // A partition whose channel is being restarted is resumed by the next channel
            _pauses.Resume(resumedPartitions.ToDictionary(partition => partition, _ => PauseReasons.User | PauseReasons.End));
        }
    }

    /// <inheritdoc cref="IKafkaConsumer.Seek" />
    public void Seek(TopicPartitionOffset topicPartitionOffset)
    {
        Check.NotNull(topicPartitionOffset);

        TopicPartition topicPartition = topicPartitionOffset.TopicPartition;

        lock (_assignmentLock)
        {
            ThrowIfNotConnected();

            // Not assigned yet, or being revoked: there's no channel to be restarted
            if (!_assignedPartitions.Contains(topicPartition))
            {
                Client.Seek(topicPartitionOffset);
                return;
            }

            MovePositionCore(topicPartitionOffset);
        }
    }

    /// <inheritdoc cref="IKafkaConsumer.GetOffsetsForTimestamps" />
    public IReadOnlyList<TopicPartitionOffset> GetOffsetsForTimestamps(IEnumerable<TopicPartitionTimestamp> topicPartitionTimestamps, TimeSpan timeout) =>
        Client.OffsetsForTimes(topicPartitionTimestamps, timeout);

    /// <inheritdoc cref="IKafkaConsumer.WaitUntilCaughtUpAsync" />
    public Task WaitUntilCaughtUpAsync(CancellationToken cancellationToken = default)
    {
        if (!_catchUp.IsEnabled)
        {
            throw new InvalidOperationException(
                $"The catch-up isn't enabled for this consumer. Set the {nameof(KafkaConsumerConfiguration.CatchUpMode)} " +
                "(e.g. via NotifyWhenCaughtUp or DisconnectWhenCaughtUp).");
        }

        return _catchUp.WaitUntilCaughtUpAsync(cancellationToken);
    }

    // Adds the partitions to the ones to catch up with, before the callbacks of the user are invoked and also if they are read only after the
    // next start or reconnection: without them, the consumer could be caught up with the others, and disconnect. With the eager protocol there
    // are no others, and the callbacks can still change the partitions: they are added once the assignment is accepted.
    internal void OnPartitionsAssigning(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        if (!IsCooperative)
            return;

        // Not in the middle of a check, which would complete the catch-up without them
        lock (_assignmentLock)
        {
            _catchUp.AddPartitions(topicPartitions);
        }
    }

    internal IReadOnlyCollection<TopicPartitionOffset> OnPartitionsAssigned(IReadOnlyCollection<TopicPartitionOffset> topicPartitionOffsets)
    {
        // The processing of the lost messages can still complete a store that began before the loss: the reconnection waits for it, and the
        // assignment that follows reads the store. The store isn't read before, since that could wait for the transaction of the subscriber.
        // Until then the assignment is accepted without being tracked, and its records are dropped.
        if (RequireReconnectIfLost(topicPartitionOffsets, out CancellationToken processingToken))
        {
            RequestHandler.RequestReconnect(processingToken);
            return topicPartitionOffsets;
        }

        // The assignment is never rejected: Confluent.Kafka requires the cooperative one to be returned unchanged, and a rejected
        // eager one would remain unconsumed until the next rebalance. The disconnect revokes it right away, unless it fails and leaves
        // the client connected: the next start then reads the whole assignment.
        if (Client.Status != ClientStatus.Disconnecting)
        {
            topicPartitionOffsets = new StoredOffsetsLoader(_offsetStoreFactory, Configuration, ServiceProvider)
                .ApplyStoredOffsets(topicPartitionOffsets);
        }

        lock (_assignmentLock)
        {
            foreach (TopicPartitionOffset topicPartitionOffset in topicPartitionOffsets)
            {
                _assignedPartitions.Add(topicPartitionOffset.TopicPartition);
                _revokedPartitions.Remove(topicPartitionOffset.TopicPartition);
                ForgetCommitsCore(topicPartitionOffset.TopicPartition);
                _positions.Assign(topicPartitionOffset);
            }

            TopicPartition[] partitions = [.. topicPartitionOffsets.Select(offset => offset.TopicPartition)];

            // Also without a current start: a channel that restarts can read them before the next start does
            _catchUp.AddPartitions(partitions);

            // Accepted without being read: the next start reads the whole assignment
            if (!TryGetStartToken(out _))
                return topicPartitionOffsets;

            // The native pause survives the revocation and the new assignment of a partition (with both the eager and the
            // cooperative assignors): resume the partitions paused by a channel that ended meanwhile (or at their end while catching up),
            // or they would never be fetched again. Resumed before the assignment is applied, they are fetched from the assigned offsets
            // only. Once the consumer is caught up, the partitions paused at their end stay paused until it's disconnected, unless they
            // are being replayed.
            ResumePausedPartitionsCore(partitions);

            StartMissingChannelsCore(partitions);
        }

        SetConnectedStatus();

        return topicPartitionOffsets;
    }

    internal void OnPartitionsRevoked(IReadOnlyList<TopicPartitionOffset> topicPartitionOffsets)
    {
        HashSet<TopicPartition> revokedPartitions = [.. topicPartitionOffsets.Select(offset => offset.TopicPartition)];
        IReadOnlyCollection<PartitionChannel> channels;

        lock (_assignmentLock)
        {
            // The eager protocol releases every partition, including the ones that a callback added to the assignment, which aren't listed
            if (!IsCooperative)
                revokedPartitions.UnionWith(_assignedPartitions);

            _revokedPartitions.UnionWith(revokedPartitions);
            channels = EndReleasedChannelsCore(revokedPartitions);
        }

        RevertConnectedStatus();

        // Only after the reading was canceled, not to process another message once the delays are interrupted
        channels.ForEach(channel => channel.Incarnation!.CancelDelays());

        // The next owner of the partitions can process their messages as soon as this callback returns: what's completed until then is still
        // committed. Never hold the assignment lock while waiting for the processing.
        Task.WhenAll(channels.Select(channel => channel.Incarnation!.Dead)).SafeWait();

        _committer.CommitAndRelease(revokedPartitions);

        lock (_assignmentLock)
        {
            foreach (TopicPartition partition in revokedPartitions)
            {
                _positions.Remove(partition);
                _restartOffsets.Remove(partition);
            }

            // The others are left to their restart
            foreach (PartitionChannel channel in channels.Where(channel => GetAssignedPartitionsCore(channel.TopicPartition).Count == 0))
            {
                _channelsManager.Unregister(channel);
            }
        }
    }

    /// <summary>
    ///     Handles the partitions that were lost instead of being revoked (e.g. after a session timeout). Another consumer might be processing
    ///     them already: the processing isn't waited for and nothing is committed, and the messages still being processed can't be committed
    ///     or stored anymore, not even if the partitions are assigned again.
    /// </summary>
    /// <param name="topicPartitionOffsets">
    ///     The lost partitions.
    /// </param>
    internal void OnPartitionsLost(IReadOnlyList<TopicPartitionOffset> topicPartitionOffsets)
    {
        HashSet<TopicPartition> lostPartitions = [.. topicPartitionOffsets.Select(offset => offset.TopicPartition)];
        IReadOnlyCollection<PartitionChannel> channels;

        lock (_assignmentLock)
        {
            // The eager protocol loses every partition, including the ones that a callback added to the assignment, which aren't listed. The
            // cooperative one can lose only some, e.g. when their topic is deleted.
            if (!IsCooperative)
                lostPartitions.UnionWith(_assignedPartitions);

            foreach (TopicPartition partition in lostPartitions)
            {
                _channelsManager.GetChannel(partition)?.LostPartitions.Add(partition);
                _restartOffsets.Remove(partition);
            }

            channels = EndReleasedChannelsCore(lostPartitions);
            _committer.ReleaseCore(lostPartitions);
        }

        RevertConnectedStatus();

        // For the partitions to be read again sooner, if they are assigned again. Only after the reading was canceled, not to process another
        // message once the delays are interrupted.
        channels.ForEach(channel => channel.Incarnation!.CancelDelays());

        // It can still include the partitions. Only after the reading and the delays were canceled, since the broker might take long to
        // respond.
        _committer.WaitForCommitInProgress();
    }

    /// <summary>
    ///     Commits the stored offsets before the client is disconnected, unless they are left to the auto-commit.
    /// </summary>
    internal void CommitStoredOffsets() => _committer.Commit();

    /// <summary>
    ///     Waits until the <see cref="IKafkaOffsetCommittedCallback" /> have been invoked for all the completed commits.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    internal Task WaitForCommitNotificationsAsync() => _committer.WaitForNotificationsAsync();

    /// <summary>
    ///     Handles the result of an automatic commit, and invokes the <see cref="IKafkaOffsetCommittedCallback" /> in the background.
    /// </summary>
    /// <param name="committedOffsets">
    ///     The result of the commit.
    /// </param>
    internal void OnAutoCommitted(CommittedOffsets committedOffsets) => _committer.OnAutoCommitted(committedOffsets);

    /// <summary>
    ///     Replaces the remembered assignment with the one of the native consumer, when it changes without a rebalance callback.
    /// </summary>
    /// <remarks>
    ///     Called when a native consumer is statically assigned and when it's released. The partitions aren't read until the next start.
    /// </remarks>
    /// <param name="partitions">
    ///     The partitions assigned statically, if any, with the offsets that they are consumed from.
    /// </param>
    internal void ResetAssignment(IReadOnlyCollection<TopicPartitionOffset> partitions)
    {
        lock (_assignmentLock)
        {
            _assignedPartitions.Clear();
            _assignedPartitions.UnionWith(partitions.Select(offset => offset.TopicPartition));
            partitions.ForEach(_positions.AssignStatically);
            _committer.ResetCore();
            _mustReconnect = false;
        }
    }

    /// <summary>
    ///     Handles the failure of a rebalance callback: the client must reconnect, now or at the next start, to get the partitions assigned
    ///     again. The partitions being assigned aren't read before that.
    /// </summary>
    /// <remarks>
    ///     If the callback throws, Confluent.Kafka drops the whole assignment without revoking it. That's not acceptable with a cooperative
    ///     rebalance: librdkafka still has partitions to be revoked, but it can't subtract them from an empty assignment, and closing the
    ///     consumer might never return.
    /// </remarks>
    /// <param name="exception">
    ///     The exception thrown by the callback.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the failure was handled and the callback must accept the rebalance, or <c>false</c> if it must throw the exception,
    ///     which is then handled by the consume loop.
    /// </returns>
    internal bool TryHandleRebalanceFailure(Exception exception)
    {
        CancellationToken processingToken;

        lock (_assignmentLock)
        {
            _mustReconnect = true;

            if (!IsCooperative)
            {
                _assignedPartitions.Clear();
                _committer.ResetCore();
                return false;
            }

            if (!TryGetStartToken(out processingToken))
            {
                // Expected while stopping, like the failure of a poll. The reconnection is left to the next start.
                _logger.LogConsumingCanceled(this, exception);
                return true;
            }
        }

        HandleFailure(exception, processingToken);
        return true;
    }

    /// <summary>
    ///     Requests a reconnection after a failure that prevents the consumer from polling, or a stop if the auto recovery is disabled.
    /// </summary>
    /// <param name="exception">
    ///     The exception.
    /// </param>
    /// <param name="processingToken">
    ///     The processing token of the start that failed.
    /// </param>
    internal void HandleFailure(Exception exception, CancellationToken processingToken)
    {
        if (Configuration.EnableAutoRecovery)
        {
            _logger.LogKafkaExceptionAutoRecovery(this, exception);
            RequestHandler.RequestReconnect(processingToken);
            return;
        }

        _logger.LogKafkaExceptionNoAutoRecovery(this, exception);

        // The exceptions thrown while stopping can be caused by the stop itself
        if (!processingToken.IsCancellationRequested)
            RequestHandler.RequestStop(null, processingToken);
    }

    /// <summary>
    ///     Starts reading the assigned partitions.
    /// </summary>
    /// <remarks>
    ///     Called by the consume loop before its first poll, once the previous loop exited. The channels that are still ending are left to
    ///     their restart.
    /// </remarks>
    internal void StartReadingAssignment()
    {
        CancellationToken processingToken;

        lock (_assignmentLock)
        {
            if (!TryGetStartToken(out processingToken))
                return;

            if (!_mustReconnect)
            {
                StartReadingAssignmentCore();
                return;
            }
        }

        RequestHandler.RequestReconnect(processingToken);
    }

    /// <summary>
    ///     Ends the specified channel, if it isn't ending already.
    /// </summary>
    /// <param name="channel">
    ///     The channel.
    /// </param>
    internal void EndChannel(PartitionChannel channel)
    {
        lock (_assignmentLock)
        {
            EndChannelCore(channel);
        }
    }

    /// <summary>
    ///     Called by the consume loop right before each poll.
    /// </summary>
    /// <returns>
    ///     The held end of partition that must be dispatched now instead of polling, or <c>null</c>.
    /// </returns>
    internal ConsumeResult<byte[]?, byte[]?>? PrepareToPoll()
    {
        lock (_assignmentLock)
        {
            // Kept while stopping: a result dropped because of the seek isn't tracked, and neither can be the ones that follow it
            if (TryGetStartToken(out _))
                _restartOffsets.Clear();

            return _heldResults.Count == 0
                ? null
                : _heldResults.Values.FirstOrDefault(result => GetLiveChannelCore(result.TopicPartition) != null);
        }
    }

    /// <summary>
    ///     Hands the polled record or end of partition over to the channel that reads the partition, waiting for it to make room if its
    ///     buffer is full. If no channel can take it, it's dropped to be fetched again later, or held if that isn't possible.
    /// </summary>
    /// <param name="consumeResult">
    ///     The polled record or end of partition.
    /// </param>
    internal void DispatchPolledResult(ConsumeResult<byte[]?, byte[]?> consumeResult)
    {
        bool isFirstAttempt = true;

        while (true)
        {
            PartitionChannel? channel;
            bool isHeld;

            lock (_assignmentLock)
            {
                try
                {
                    channel = GetReadingChannelCore(consumeResult, isFirstAttempt);
                }
                catch (Exception)
                {
                    // The client returned the result already, and wouldn't return it again if the next start kept the connection
                    _mustReconnect = true;
                    throw;
                }

                if (consumeResult.IsPartitionEOF)
                    channel?.UnreadEnds[consumeResult.TopicPartition] = consumeResult;
                else
                    channel?.SetTracker(consumeResult.TopicPartition, _positions.GetOrAddTracker(consumeResult.TopicPartition));

                isHeld = _heldResults.GetValueOrDefault(consumeResult.TopicPartition) == consumeResult;
            }

            if (channel == null)
            {
                if (!isHeld)
                    _logger.LogPolledMessageDropped(this, consumeResult);

                return;
            }

            if (_channelsManager.Write(channel, consumeResult))
                return;

            // The channel began to end while waiting for room
            isFirstAttempt = false;
        }
    }

    /// <summary>
    ///     Gets the offsets to be stored to the client side offset store together with the processed messages.
    /// </summary>
    /// <remarks>
    ///     See <see cref="GetProcessedOffsetsCore" />. The offsets of a lost partition aren't returned, since its next owner might have stored
    ///     later ones already.
    /// </remarks>
    /// <param name="context">
    ///     The context of the messages.
    /// </param>
    /// <param name="includeRevokedPartitions">
    ///     Whether the offsets of the partitions being revoked are returned as well.
    /// </param>
    /// <returns>
    ///     The offset of the last processed message of each partition.
    /// </returns>
    internal IReadOnlyCollection<StorableOffset> GetStorableOffsets(ConsumerPipelineContext context, bool includeRevokedPartitions)
    {
        lock (_assignmentLock)
        {
            return
            [
                .. GetProcessedOffsetsCore(context)
                    .Where(offset => includeRevokedPartitions || IsNotRevoked(offset.TopicPartition))
                    .Select(offset => new StorableOffset(offset, _positions.GetReplacement(offset.TopicPartition)))
            ];
        }
    }

    /// <summary>
    ///     Gets the offsets to be sent to the Kafka transaction that commits the processed messages.
    /// </summary>
    /// <remarks>
    ///     See <see cref="GetProcessedOffsetsCore" />.
    /// </remarks>
    /// <param name="context">
    ///     The context of the messages.
    /// </param>
    /// <returns>
    ///     The offsets to be committed, which are the ones of the next messages, and the metadata of the membership that they belong to.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The partition of any of the messages was lost.
    /// </exception>
    internal (IReadOnlyCollection<TopicPartitionOffset> Offsets, IConsumerGroupMetadata GroupMetadata) GetTransactionOffsets(
        ConsumerPipelineContext context)
    {
        KafkaOffset[] ownOffsets = GetOwnOffsets(context);

        // In a single section: the metadata read after a loss can already be the one of a new membership, and the broker would accept the
        // offsets. If the partitions are lost afterwards, it refuses the outdated metadata.
        lock (_assignmentLock)
        {
            // The messages of the other partitions of a stream might have been processed in the transaction as well
            TopicPartition? lostPartition =
                ownOffsets.FirstOrDefault(offset => !IsCommittableOffsetCore(offset))?.TopicPartition ??
                (context.UnboundedSequence != null ? GetSourceChannelCore(ownOffsets[0])!.LostPartitions.FirstOrDefault() : null);

            if (lostPartition != null)
            {
                throw new InvalidOperationException(
                    $"The transaction can't be committed because the partition {lostPartition} was lost while its messages were being " +
                    "processed.");
            }

            return (
                [
                    .. GetProcessedOffsetsCore(context)
                        .Select(offset => new TopicPartitionOffset(offset.TopicPartition, offset.Offset + 1))
                ],
                Client.GetConsumerGroupMetadata());
        }
    }

    // Called by the reader for the timeouts of the buffered chunked messages, without holding any lock
    internal bool IsPausedAtEnd(IBrokerMessageIdentifier brokerMessageIdentifier)
    {
        lock (_assignmentLock)
        {
            return _pauses.GetReasons(((KafkaOffset)brokerMessageIdentifier).TopicPartition).HasFlag(PauseReasons.End);
        }
    }

    internal bool OnPollTimeout(LogMessage logMessage)
    {
        if (Configuration.EnableAutoRecovery)
        {
            _logger.LogPollTimeoutAutoRecovery(logMessage, this);
            TriggerReconnectAsync().FireAndForget();
        }
        else
        {
            _logger.LogPollTimeoutNoAutoRecovery(logMessage, this);
            RevertConnectedStatus();
        }

        return true;
    }

    // Called by the channel reader after a record (or the end of the partition, with a null offset) is handled. While the partition isn't
    // caught up, its end completes the pending batches, which otherwise wouldn't complete until full or until their max wait time elapses.
    internal async ValueTask OnRecordReadAsync(PartitionChannel channel, TopicPartition topicPartition, Offset? offset)
    {
        if (!_catchUp.IsTracking)
            return;

        lock (_assignmentLock)
        {
            CheckCaughtUpCore([topicPartition]);

            // The last record before the end is enough: when it's read again, the client might not report the end right after it (e.g. if
            // more records were produced)
            if (_catchUp.GetRemainingEnd(topicPartition) is not { } endOffset || offset < endOffset.Value - 1)
                return;

            // Only the first time if its last records are waiting for other ones, or every later record would complete the batches
            if (!channel.PartitionsReadToEnd.Add(topicPartition) && IsCaughtUpCore(topicPartition, endOffset, out _))
                return;
        }

        foreach (BatchSequence batchSequence in channel.SequenceStore.GetPendingSequences().OfType<BatchSequence>())
        {
            await batchSequence.CompleteEarlyAsync().ConfigureAwait(false);
        }
    }

    internal async Task HandleMessageAsync(
        Message<byte[]?, byte[]?> message,
        TopicPartitionOffset topicPartitionOffset,
        ISequenceStore sequenceStore,
        Guid sourceChannelInstanceId)
    {
        // Reserve room for the key and timestamp headers
        MessageHeaderCollection headers = message.Headers.ToSilverbackHeaders(2);

        KafkaConsumerEndpoint endpoint = _endpointsCache.GetEndpoint(topicPartitionOffset.TopicPartition);

        if (message.Key != null)
            headers.AddOrReplace(KafkaMessageHeaders.MessageKey, Encoding.UTF8.GetString(message.Key));

        headers.AddOrReplace(KafkaMessageHeaders.Timestamp, message.Timestamp.UtcDateTime.ToString("O"));

        await HandleMessageAsync(
                message.Value,
                headers,
                endpoint,
                new KafkaOffset(topicPartitionOffset, sourceChannelInstanceId),
                sequenceStore)
            .ConfigureAwait(false);
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.StartCoreAsync()" />
    /// <remarks>
    ///     The assigned partitions are read by the consume loop, before its first poll. It doesn't wait for the channels that are still ending.
    /// </remarks>
    protected override ValueTask StartCoreAsync()
    {
        lock (_assignmentLock)
        {
            if (_assignedPartitions.Count > 0 && !_mustReconnect)
                SetConnectedStatus();
        }

        StartConsumeLoopHandler();

        return default;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.StopCoreAsync()" />
    protected override ValueTask StopCoreAsync()
    {
        // In a single section, for a channel that is being started concurrently to be either found or not started at all
        lock (_assignmentLock)
        {
            IReadOnlyCollection<PartitionChannel> channels = _channelsManager.GetRegisteredChannels();
            channels.ForEach(EndChannelCore);
            _channelsStopping = Task.WhenAll(channels.Select(channel => channel.Incarnation!.Dead));
        }

        _consumeLoopHandler.StopAsync().FireAndForget();

        return default;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.WaitUntilConsumingStoppedCoreAsync" />
    protected override async ValueTask WaitUntilConsumingStoppedCoreAsync() =>
        await Task.WhenAll(WaitUntilChannelsManagerStopsAsync(), WaitUntilConsumeLoopHandlerStopsAsync()).ConfigureAwait(false);

    /// <inheritdoc cref="Consumer{TIdentifier}.IsStillAssigned" />
    protected override bool IsStillAssigned(KafkaOffset brokerMessageIdentifier)
    {
        Check.NotNull(brokerMessageIdentifier);

        lock (_assignmentLock)
        {
            return GetOwnerChannelCore(brokerMessageIdentifier) is { IsRolledBack: false };
        }
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.CommitCoreAsync(IReadOnlyCollection{TIdentifier})" />
    protected override ValueTask CommitCoreAsync(IReadOnlyCollection<KafkaOffset> brokerMessageIdentifiers)
    {
        Check.NotNull(brokerMessageIdentifiers);

        lock (_assignmentLock)
        {
            CommitPrefixesCore(brokerMessageIdentifiers);
        }

        return default;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.RollbackCoreAsync(IReadOnlyCollection{TIdentifier})" />
    protected override ValueTask RollbackCoreAsync(IReadOnlyCollection<KafkaOffset> brokerMessageIdentifiers)
    {
        Check.NotNull(brokerMessageIdentifiers);

        KafkaOffset[] offsets = [.. brokerMessageIdentifiers];
        bool isRolledBack = false;

        // Even if the consumer is stopping, for the following messages to be neither processed nor committed
        lock (_assignmentLock)
        {
            foreach (KafkaOffset offset in offsets)
            {
                if (!IsCommittableOffsetCore(offset))
                    continue;

                PartitionChannel channel = GetSourceChannelCore(offset)!;
                channel.GetTracker(offset.TopicPartition)?.TrackRollback(offset.Offset);

                // Not consumed again by this consumer
                if (!IsNotRevoked(offset.TopicPartition))
                    continue;

                channel.IsRolledBack = true;
                EndChannelCore(channel);
                isRolledBack = true;
            }
        }

        if (!isRolledBack)
            _logger.LogRollbackRestartSkipped(this);

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.Dispose(bool)" />
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!disposing || _isDisposed)
            return;

        _consumeLoopHandler.Dispose();
        _channelsManager.Dispose();

        Client.Initializing.RemoveHandler(OnClientConnectingAsync);
        Client.Initialized.RemoveHandler(OnClientConnectedAsync);

        _isDisposed = true;
    }

    private static KafkaOffset[] GetOwnOffsets(ConsumerPipelineContext context) => [.. context.GetOwnIdentifiers().Cast<KafkaOffset>()];

    // The native consumer is about to be (re)created: nothing tracked before can be consumed again from it, the new consumer resumes from the
    // committed offsets and none of its partitions is paused. Not once it's connected, since another thread could have started consuming
    // already.
    private ValueTask OnClientConnectingAsync(BrokerClient client)
    {
        lock (_assignmentLock)
        {
            _positions.Clear();
            _pauses.Clear();
            _heldResults.Clear();
            _restartOffsets.Clear();
            _channelsManager.GetRegisteredChannels().ForEach(channel => channel.UnreadEnds.Clear());
            _catchUp.Reset();
        }

        return default;
    }

    private ValueTask OnClientConnectedAsync(BrokerClient client) => StartByConnectionAsync();

    // Must be called while holding the assignment lock. Returns the assigned partitions read by the same channel as the specified one, itself
    // included.
    private HashSet<TopicPartition> GetAssignedPartitionsCore(TopicPartition topicPartition)
    {
        if (!Configuration.ProcessPartitionsIndependently)
            return _assignedPartitions;

        return _assignedPartitions.Contains(topicPartition) ? [topicPartition] : [];
    }

    // Must be called while holding the assignment lock
    private PartitionChannel? GetLiveChannelCore(TopicPartition topicPartition) =>
        TryGetStartToken(out _) && _channelsManager.GetChannel(topicPartition) is { IsEnding: false } channel ? channel : null;

    // Must be called while holding the assignment lock. Finds the channel that can take the polled result, or returns null if it must be
    // dropped or is held. Unless the consumer is stopping, the partition of a dropped result is then paused or sought: only one of them makes
    // the client report the end of a partition again.
    private PartitionChannel? GetReadingChannelCore(ConsumeResult<byte[]?, byte[]?> consumeResult, bool isFirstAttempt)
    {
        TopicPartition topicPartition = consumeResult.TopicPartition;

        if (!_assignedPartitions.Contains(topicPartition))
        {
            // The eager revocation doesn't list the partitions added to the assignment by a callback
            _heldResults.Remove(topicPartition);
            return null;
        }

        // Before anything can drop the record
        if (isFirstAttempt && !consumeResult.IsPartitionEOF)
            _catchUp.OnRecordPolled(consumeResult.TopicPartitionOffset);

        if (IsWaitingForLookupCore(consumeResult, isFirstAttempt))
            return null;

        if (_heldResults.TryGetValue(topicPartition, out ConsumeResult<byte[]?, byte[]?>? heldResult))
        {
            if (heldResult == consumeResult)
                return GetChannelForHeldResultCore(consumeResult);

            // Reported again after the later record
            _heldResults.Remove(topicPartition);
        }

        if (!consumeResult.IsPartitionEOF && !_restartOffsets.ContainsKey(topicPartition) &&
            _positions.GetSoughtOffset(topicPartition) is { } soughtOffset)
        {
            LeaveRecordToNextChannelCore(consumeResult, soughtOffset);
            return null;
        }

        if (!TryGetStartToken(out _))
            return GetChannelWhileStoppingCore(consumeResult, isFirstAttempt);

        // The partition was sought since Consume was called: nothing tells whether the result was fetched before or after the seek, and a later
        // record must not be processed before the sought one. Tracking it isn't needed, since it's fetched again. If no channel was started
        // from the sought offset yet, the partition is still paused.
        if (_restartOffsets.TryGetValue(topicPartition, out TopicPartitionOffset? restartOffset))
        {
            if (_positions.GetSoughtOffset(topicPartition) == null)
                Client.Seek(restartOffset);

            return null;
        }

        return GetLiveChannelOrPauseCore(consumeResult, isFirstAttempt);
    }

    // Must be called while holding the assignment lock, with the result held for the partition, which stays held until a channel can take it
    private PartitionChannel? GetChannelForHeldResultCore(ConsumeResult<byte[]?, byte[]?> heldResult)
    {
        PartitionChannel? channel = GetLiveChannelCore(heldResult.TopicPartition);

        if (channel != null)
        {
            _heldResults.Remove(heldResult.TopicPartition);
            TrackEndOfPartitionCore(heldResult.TopicPartitionOffset);
        }

        return channel;
    }

    // Must be called while holding the assignment lock, with a record of the position that was sought to, which no channel started from yet. The
    // next channel seeks to it, or to the preceding one that was left to it already.
    private void LeaveRecordToNextChannelCore(ConsumeResult<byte[]?, byte[]?> consumeResult, Offset soughtOffset)
    {
        if (soughtOffset.Value < 0)
        {
            _positions.Seek(consumeResult.TopicPartitionOffset);
            _catchUp.OnSought(consumeResult.TopicPartitionOffset);
        }

        if (TryGetStartToken(out _))
            PauseCore([consumeResult.TopicPartition]);
    }

    // Must be called while holding the assignment lock. The consumer is stopping, but its channels might still be live: no record is dispatched
    // anymore, since nothing would process it. The next start seeks back to the first unresolved record. The end of the partition is still
    // handed over to the channel, since it isn't reported again if there's nothing to seek back to. Not if the partition was sought since
    // Consume was called, or no channel started from the sought offset yet: the next start seeks it again. The result can then belong to the
    // position preceding the seek and isn't even tracked.
    private PartitionChannel? GetChannelWhileStoppingCore(ConsumeResult<byte[]?, byte[]?> consumeResult, bool isFirstAttempt)
    {
        TopicPartition topicPartition = consumeResult.TopicPartition;
        bool isSought = _restartOffsets.ContainsKey(topicPartition) || _positions.GetSoughtOffset(topicPartition)?.Value >= 0;

        if (isFirstAttempt && !isSought)
            TryTrackPolledResultCore(consumeResult);

        if (!consumeResult.IsPartitionEOF || isSought)
            return null;

        if (_channelsManager.GetChannel(topicPartition) is { IsEnding: false } channel)
            return channel;

        if (IsPositionUnknownCore(topicPartition))
            _heldResults[topicPartition] = consumeResult;

        return null;
    }

    // Must be called while holding the assignment lock, with a result of the current position of the partition. If no channel can take it, it's
    // fetched again once the next channel is started, or held if that isn't possible.
    private PartitionChannel? GetLiveChannelOrPauseCore(ConsumeResult<byte[]?, byte[]?> consumeResult, bool isFirstAttempt)
    {
        TopicPartition topicPartition = consumeResult.TopicPartition;

        if (_channelsManager.GetChannel(topicPartition) is { IsEnding: false } channel)
        {
            return !isFirstAttempt || TryTrackPolledResultCore(consumeResult) ? channel : null;
        }

        // The partition can be neither paused nor sought, for its end to be reported again
        if (consumeResult.IsPartitionEOF && IsPositionUnknownCore(topicPartition))
        {
            _heldResults[topicPartition] = consumeResult;
            return null;
        }

        // The next channel seeks back to the record. A dropped end of partition is reported again instead.
        if (!consumeResult.IsPartitionEOF && isFirstAttempt)
            TryTrackPolledResultCore(consumeResult);

        PauseCore([topicPartition]);

        return null;
    }

    // Must be called while holding the assignment lock. Returns whether the result must be dropped because the partition was sought to an offset
    // that the client looks up in the background, and the result doesn't belong to the new position or can't be told from an older one.
    // Otherwise the wait ends, and an end of partition is held until a channel can take it.
    private bool IsWaitingForLookupCore(ConsumeResult<byte[]?, byte[]?> consumeResult, bool isFirstAttempt)
    {
        TopicPartition topicPartition = consumeResult.TopicPartition;

        if (!_restartOffsets.TryGetValue(topicPartition, out TopicPartitionOffset? restartOffset) || restartOffset.Offset.Value >= 0)
            return false;

        if (!IsReturnedAfterLookupCore(consumeResult, restartOffset, isFirstAttempt))
            return true;

        _restartOffsets.Remove(topicPartition);

        if (consumeResult.IsPartitionEOF)
            _heldResults[topicPartition] = consumeResult;

        return false;
    }

    // Must be called while holding the assignment lock, with the result of the Consume that was running while the partition was sought to an
    // offset that the client looks up in the background. Returns whether the result belongs to the new position, or might at least: nothing
    // tells it for the end of the partition. Until the lookup is completed, pausing or seeking the partition again starts it over, which skips
    // the records produced in the meantime unless the partition was sought to its beginning.
    private bool IsReturnedAfterLookupCore(
        ConsumeResult<byte[]?, byte[]?> consumeResult,
        TopicPartitionOffset soughtOffset,
        bool isFirstAttempt)
    {
        TopicPartition topicPartition = consumeResult.TopicPartition;
        bool isBeginning = soughtOffset.Offset == Offset.Beginning ||
                           soughtOffset.Offset == Offset.Unset && Configuration.AutoOffsetReset == AutoOffsetReset.Earliest;

        // The end of the partition was waiting for the channel to make room when the partition was sought. The seek also unset the position, and
        // only returning a record sets it again.
        if (consumeResult.IsPartitionEOF
                ? !isFirstAttempt
                : Client.GetPosition(topicPartition) != consumeResult.Offset + 1)
        {
            return false;
        }

        if (!isBeginning)
            return !consumeResult.IsPartitionEOF || !IsEndBeforeTailCore(consumeResult.TopicPartitionOffset, soughtOffset.Offset);

        // An old end of partition, if taken for the new one, would complete the catch-up before the replay, and an old record can have set the
        // position too, if the partition was sought while the client was returning it. Seeking to the beginning again leads to the same
        // record or end of partition, whether the lookup was completed or not.
        Client.Seek(soughtOffset);

        return false;
    }

    // Must be called while holding the assignment lock, with an end of partition returned while the client was looking up the sought offset.
    // Returns whether it precedes the seek, because any of the last records that the partition was sought back to was polled already: it's
    // returned again, followed by another end of partition. Otherwise there might be nothing left to be read, and no other end would follow.
    private bool IsEndBeforeTailCore(TopicPartitionOffset endOfPartition, Offset soughtOffset) =>
        soughtOffset.Value < EndRelativeOffsetsBase &&
        _catchUp.GetLastPolledOffset(endOfPartition.TopicPartition) >= endOfPartition.Offset - (EndRelativeOffsetsBase - soughtOffset.Value);

    // Must be called while holding the assignment lock, before a channel can take the result. Returns false if it's a record whose offset went
    // back: the position was moved to it and the client returns it again.
    private bool TryTrackPolledResultCore(ConsumeResult<byte[]?, byte[]?> consumeResult)
    {
        if (consumeResult.IsPartitionEOF)
        {
            TrackEndOfPartitionCore(consumeResult.TopicPartitionOffset);
            return true;
        }

        if (_positions.GetTracker(consumeResult.TopicPartition) is { } tracker && consumeResult.Offset < tracker.ExpectedOffset)
        {
            _logger.LogOffsetWentBack(consumeResult.TopicPartitionOffset, tracker.ExpectedOffset.Value, this);

            // The partition has to be read up to its new end, which is reported after the records that follow
            _catchUp.ForgetEnd(consumeResult.TopicPartition);

            if (tracker.IsPolled)
            {
                MovePositionCore(consumeResult.TopicPartitionOffset);
                return false;
            }

            // No previous record is being processed
            _positions.StartOver(consumeResult.TopicPartitionOffset);
            _catchUp.OnRecordPolled(consumeResult.TopicPartitionOffset);
        }

        if (TryLeaveRecordPastEndCore(consumeResult.TopicPartitionOffset))
            return false;

        TrackRecordCore(consumeResult.TopicPartitionOffset);

        return true;
    }

    // Must be called while holding the assignment lock, before tracking the record. Only the user lets a partition be consumed past the end it's
    // paused at, but the record can be returned if the partition was resumed to be read again or for the client to look up an offset, which
    // turned out to be past the end. It's then returned again once the partition is resumed.
    private bool TryLeaveRecordPastEndCore(TopicPartitionOffset record)
    {
        if (!(record.Offset >= _catchUp.GetEnd(record.TopicPartition)) || !TryPauseAtEndCore(record.TopicPartition))
            return false;

        if (IsPositionUnknownCore(record.TopicPartition))
            _positions.Restart(record);

        SeekCore(record);

        // The client doesn't report the end of a paused partition: it's dispatched before the next poll
        _heldResults[record.TopicPartition] = new ConsumeResult<byte[]?, byte[]?>
        {
            IsPartitionEOF = true,
            TopicPartitionOffset = record
        };

        return true;
    }

    // Must be called while holding the assignment lock
    private void TrackRecordCore(TopicPartitionOffset record)
    {
        // The client looked up the offset that the partition was sought to
        if (IsPositionUnknownCore(record.TopicPartition))
            _catchUp.OnSought(record);

        _positions.Track(record);
    }

    // Must be called while holding the assignment lock. The end of partition is a position, not a record to be consumed again after a restart.
    private void TrackEndOfPartitionCore(TopicPartitionOffset endOfPartition)
    {
        TopicPartition topicPartition = endOfPartition.TopicPartition;
        ResolvedPrefixTracker? tracker = _positions.GetSoughtOffset(topicPartition) == null ? _positions.GetTracker(topicPartition) : null;

        // Right after the last record, for it to be recognized also if other offsets (e.g. the ones of control records) precede the end
        Offset endOffset = tracker?.IsPolled == true ? tracker.ExpectedOffset!.Value : endOfPartition.Offset;

        // Not its actual offset: the end might precede the lookup
        if (IsPositionUnknownCore(topicPartition))
            _positions.SetEnd(topicPartition);
        else
            _positions.GetTracker(topicPartition)!.TrackEnd();

        _catchUp.SetEnd(new TopicPartitionOffset(topicPartition, endOffset));

        TryPauseAtEndCore(topicPartition);
        CheckCaughtUpCore([topicPartition]);
    }

    // Must be called while holding the assignment lock. The partition doesn't need to be consumed any further before disconnecting. Not if it
    // was paused at its end already and the user resumed it.
    private bool TryPauseAtEndCore(TopicPartition topicPartition)
    {
        if (_catchUp.Mode != CatchUpMode.Disconnect ||
            Client.Status != ClientStatus.Initialized ||
            !_catchUp.MustPauseAtEnd(topicPartition))
        {
            return false;
        }

        _pauses.Pause([topicPartition], PauseReasons.End);

        return true;
    }

    // Must be called while holding the assignment lock, whenever a record is read or resolved, the end of the partition is reached or its
    // position is moved
    private void CheckCaughtUpCore(IEnumerable<TopicPartition> topicPartitions)
    {
        foreach (TopicPartition topicPartition in topicPartitions)
        {
            if (_catchUp.GetRemainingEnd(topicPartition) is { } endOffset &&
                IsCaughtUpCore(topicPartition, endOffset, out bool isAnyRecordWaiting) &&
                !isAnyRecordWaiting)
            {
                _catchUp.MarkCaughtUp(topicPartition);
            }
        }

        // The records that are waiting for other ones can start being processed at any time, or be rolled back
        if (_catchUp.GetRemainingEnds() is { } ends && ends.All(end => IsCaughtUpCore(end.TopicPartition, end.Offset, out _)))
            NotifyCaughtUp(_catchUp.Complete());
    }

    // Must be called while holding the assignment lock. Returns whether every record before the end is either resolved or waiting for other ones
    // (e.g. the chunks of an incomplete message).
    private bool IsCaughtUpCore(TopicPartition topicPartition, Offset endOffset, out bool isAnyRecordWaiting)
    {
        ChannelIncarnation? incarnation = _channelsManager.GetChannel(topicPartition)?.Incarnation;

        // The records that were skipped by a seek can still be being processed. The ones whose processing was canceled are never resolved, but
        // the channel is unregistered once it's dead.
        if (_positions.GetSoughtOffset(topicPartition) is { } soughtOffset)
        {
            IReadOnlyCollection<IBrokerMessageIdentifier> unresolvedIdentifiers = incarnation?.Ledger.GetUnresolved() ?? [];
            isAnyRecordWaiting = unresolvedIdentifiers.Count > 0;

            return (soughtOffset == Offset.End || soughtOffset.Value >= endOffset.Value) &&
                   (!isAnyRecordWaiting || incarnation!.Ledger.AreWaitingForInput(unresolvedIdentifiers));
        }

        // Read before the ledger: the records are tracked while holding the lock, but resolved without it. A record found unresolved is then
        // either still waiting or processed meanwhile, whose resolution checks the partition again. There is no tracker if the partition was
        // released while it was being replayed.
        ResolvedPrefixTracker? tracker = _positions.GetTracker(topicPartition);
        IReadOnlyCollection<long>? unresolvedOffsets = tracker?.GetUnresolvedUntil(endOffset);
        isAnyRecordWaiting = unresolvedOffsets?.Count > 0;

        if (unresolvedOffsets == null)
            return false;

        KafkaOffset[] offsets =
            [.. unresolvedOffsets.Where(offset => !tracker!.IsLeftOut(offset)).Select(offset => new KafkaOffset(topicPartition, offset))];

        return offsets.Length == 0 || incarnation?.Ledger.AreWaitingForInput(offsets) == true;
    }

    // Requires a reconnection if the messages that any of the assigned partitions had before being lost might still be being processed, and
    // storing their offsets. Returns whether a reconnection is required, also by a previous failure. A dead channel can still be registered
    // if its restart hasn't run yet.
    private bool RequireReconnectIfLost(IReadOnlyCollection<TopicPartitionOffset> assignedOffsets, out CancellationToken processingToken)
    {
        lock (_assignmentLock)
        {
            TryGetStartToken(out processingToken);

            if (Configuration.ClientSideOffsetStore != null &&
                assignedOffsets.Any(offset =>
                    _channelsManager.GetChannel(offset.TopicPartition) is { Incarnation.Dead.IsCompleted: false } channel &&
                    channel.LostPartitions.Contains(offset.TopicPartition)))
            {
                _mustReconnect = true;
            }

            return _mustReconnect;
        }
    }

    // Must be called while holding the assignment lock. Ends the channels of the revoked or lost partitions, and returns them together with
    // the ones that were ending already.
    private PartitionChannel[] EndReleasedChannelsCore(HashSet<TopicPartition> releasedPartitions)
    {
        PartitionChannel[] channels = [.. releasedPartitions.Select(_channelsManager.GetChannel).OfType<PartitionChannel>().Distinct()];
        PartitionChannel[] liveChannels = [.. channels.Where(channel => !channel.IsEnding)];

        channels.ForEach(channel => channel.Incarnation!.NotifyPartitionTakenAway());

        // Before pausing the retained partitions and releasing the lock, for a cancellation caused by the release to never be handled as
        // a failure of the processing
        liveChannels.ForEach(CancelChannelCore);

        ForgetReleasedPartitionsCore(releasedPartitions);
        releasedPartitions.ForEach(ForgetCommitsCore);

        // The partitions that aren't released but share the channel, whose records are consumed again
        liveChannels.ForEach(PauseForRestartCore);

        // A consumer that is stopping (e.g. disconnecting) or must reconnect doesn't necessarily read the partitions left: neither the release
        // nor the messages completed afterward make it caught up
        if (_mustReconnect || !TryGetStartToken(out _))
            _catchUp.Suspend();

        _catchUp.RetainPartitions(_assignedPartitions);
        CheckCaughtUpCore([]);

        return channels;
    }

    // Must be called while holding the assignment lock
    private void StartReadingAssignmentCore()
    {
        _revokedPartitions.ExceptWith(_assignedPartitions);

        _catchUp.StartReading(_assignedPartitions);
        CheckCaughtUpCore([]);

        if (_assignedPartitions.Count > 0)
            SetConnectedStatus();

        foreach (TopicPartition partition in _assignedPartitions)
        {
            // The end of the partition might have been discarded by the stop: it's reported again only after a seek. The special offsets
            // aren't sought, since they would be looked up again, skipping the records produced in the meantime. The offsets that the
            // partition was sought to are left to the start of the channel.
            if (_positions.GetSoughtOffset(partition) == null &&
                _positions.GetTracker(partition) is { IsPolled: false, StartOffset.IsSpecial: false, RestartOffset: null } tracker)
            {
                SeekCore(new TopicPartitionOffset(partition, tracker.StartOffset));
            }
        }

        StartMissingChannelsCore(_assignedPartitions);
    }

    // Must be called while holding the assignment lock. The channels that are ending are left to their restart.
    private void StartMissingChannelsCore(IEnumerable<TopicPartition> topicPartitions)
    {
        // Checked one by one, since the partitions processed together share the channel started for the first one
        foreach (TopicPartition topicPartition in topicPartitions.Where(partition => _channelsManager.GetChannel(partition) == null))
        {
            TryStartChannelCore(topicPartition);
        }
    }

    // Must be called while holding the assignment lock, when no channel is registered for the partition
    private bool TryStartChannelCore(TopicPartition topicPartition)
    {
        HashSet<TopicPartition> partitions = GetAssignedPartitionsCore(topicPartition);

        if (partitions.Count == 0 || !TryGetStartToken(out CancellationToken processingToken))
            return false;

        foreach (TopicPartition partition in partitions)
        {
            if (_positions.GetSoughtOffset(partition) is { } soughtOffset)
            {
                StartFromSoughtOffsetCore(new TopicPartitionOffset(partition, soughtOffset));
                continue;
            }

            // Null if there's nothing to be consumed again
            if (_positions.GetTracker(partition)?.RestartOffset is not { } firstOffset)
                continue;

            TopicPartitionOffset restartOffset = new(partition, firstOffset);

            SeekCore(restartOffset);
            _positions.Restart(restartOffset);
            _restartOffsets[partition] = restartOffset;
            ForgetHeldResultCore(partition);
        }

        ResumePausedPartitionsCore(partitions);
        _channelsManager.StartReading(topicPartition, SubscribersCancellation, processingToken);

        return true;
    }

    // Must be called while holding the assignment lock. The sought offset wins over the ones that were rolled back and over the stored ones.
    // It's sought again, since the poll in progress may have moved the position in the meantime, unless the client is still looking it up.
    private void StartFromSoughtOffsetCore(TopicPartitionOffset soughtOffset)
    {
        TopicPartition topicPartition = soughtOffset.TopicPartition;

        if (soughtOffset.Offset.Value >= 0)
        {
            // Resumed first, since only the seek makes an idle client fetch the records at once
            ResumePausedPartitionsCore([topicPartition]);
            SeekCore(soughtOffset);
            _restartOffsets[topicPartition] = soughtOffset;
        }

        // Not if the client failed: the next start seeks the partition again
        _positions.StartFromSoughtOffset(topicPartition);
    }

    // Must be called while holding the assignment lock. Seeks the partition, whose channel is replaced by one that starts from the offset. Until
    // then what's left of the channel can still be committed.
    private void MovePositionCore(TopicPartitionOffset topicPartitionOffset)
    {
        TopicPartition topicPartition = topicPartitionOffset.TopicPartition;

        SeekClientCore(topicPartitionOffset);

        _positions.Seek(topicPartitionOffset);
        _catchUp.OnSought(topicPartitionOffset);
        _restartOffsets[topicPartition] = topicPartitionOffset;
        ForgetHeldResultCore(topicPartition);

        // Even if the channel is ending already, for its processing not to be waited for longer than necessary
        if (_channelsManager.GetChannel(topicPartition) is { } channel)
        {
            channel.Incarnation!.NotifyRepositioned();
            EndChannelCore(channel);
            CancelIncarnationCoreAsync(channel.Incarnation).FireAndForget();
        }

        // Checked again when what's left of the channel is processed, or once it's dead (see ReplaceChannelCore)
        CheckCaughtUpCore([topicPartition]);
    }

    // Must be called while holding the assignment lock. The token is canceled at once, but the callbacks registered on it are invoked by another
    // thread and nothing waits for them.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task CancelIncarnationCoreAsync(ChannelIncarnation incarnation)
    {
        try
        {
            await incarnation.SubscribersTokenSource!.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogSubscribersCancellationError(this, ex);
        }
    }

    // Must be called while holding the assignment lock. Seeks the client, leaving everything as it was if it fails.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The caller gets the exception of the seek")]
    private void SeekClientCore(TopicPartitionOffset topicPartitionOffset)
    {
        TopicPartition topicPartition = topicPartitionOffset.TopicPartition;
        PauseReasons previousReasons = _pauses.GetReasons(topicPartition);

        // Paused until a channel is started from the new position, except for the offsets that the client looks up in the background: until
        // then, pausing or resuming the partition would start the lookup over and skip the records produced in the meantime. In that case the
        // first polled record pauses it, if no channel can take it.
        PauseReasons reasons = topicPartitionOffset.Offset.Value >= 0
            ? previousReasons | PauseReasons.Restart
            : previousReasons & ~PauseReasons.Restart;

        // Neither if the partition was paused at its end and has to be read again
        if (topicPartitionOffset.Offset.Value < 0 &&
            topicPartitionOffset.Offset != Offset.End &&
            !_catchUp.IsPartitionCaughtUp(topicPartition))
        {
            reasons &= ~PauseReasons.End;
        }

        // Before seeking, because pausing the partition afterwards could undo the seek (see PartitionPauses)
        ChangePauseReasonsCore(topicPartition, previousReasons, reasons);

        try
        {
            Client.Seek(topicPartitionOffset);
        }
        catch (Exception) when (reasons != previousReasons)
        {
            try
            {
                ChangePauseReasonsCore(topicPartition, reasons, previousReasons);
            }
            catch (Exception)
            {
                // The client is disconnected
            }

            throw;
        }
    }

    // Must be called while holding the assignment lock. The reasons are either added or removed.
    private void ChangePauseReasonsCore(TopicPartition topicPartition, PauseReasons fromReasons, PauseReasons toReasons)
    {
        if ((toReasons & ~fromReasons) is var addedReasons and not PauseReasons.None)
            _pauses.Pause([topicPartition], addedReasons);
        else if ((fromReasons & ~toReasons) is var removedReasons and not PauseReasons.None)
            _pauses.Resume(new Dictionary<TopicPartition, PauseReasons> { [topicPartition] = removedReasons });
    }

    // As the client does, but also when it has nothing to pause or resume
    private void ThrowIfNotConnected()
    {
        if (Client.Status != ClientStatus.Initialized)
            throw new InvalidOperationException("The consumer is not connected.");
    }

    // Must be called while holding the assignment lock
    private void SeekCore(TopicPartitionOffset topicPartitionOffset)
    {
        Client.Seek(topicPartitionOffset);
        _logger.LogPartitionOffsetReset(topicPartitionOffset, this);
    }

    // Must be called while holding the assignment lock
    private void EndChannelCore(PartitionChannel channel)
    {
        if (channel.IsEnding)
            return;

        CancelChannelCore(channel);
        PauseForRestartCore(channel);
    }

    // Must be called while holding the assignment lock, only once per channel. From here on no message is written to the channel, which stays
    // registered, so that no other one can be started for the same partitions, until it's dead.
    private void CancelChannelCore(PartitionChannel channel)
    {
        // The records that are waiting for other ones don't have to be consumed again for the partition to be caught up, unless another
        // channel reads them again. It can be told only now, since they are rolled back with the channel.
        ILookup<TopicPartition, long> waitingOffsets = channel.Incarnation!.Ledger.GetWaitingForInput()
            .Cast<KafkaOffset>()
            .ToLookup(offset => offset.TopicPartition, offset => offset.Offset.Value);

        foreach (TopicPartition topicPartition in GetAssignedPartitionsCore(channel.TopicPartition))
        {
            channel.GetTracker(topicPartition)?.LeaveOut(waitingOffsets[topicPartition]);
        }

        channel.CancelReading();
        channel.Complete();

        // Neither tracked by the incarnation, whose end it waits for, nor executed as part of the calling one
        DetachedTask.RunAsync(() => RestartChannelAsync(channel)).FireAndForget();
    }

    // Must be called while holding the assignment lock. Not to fetch the records that no channel can take. The partitions whose position is
    // still being looked up are paused once a record is polled instead (see SeekClientCore).
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The channel must end anyway")]
    private void PauseForRestartCore(PartitionChannel channel)
    {
        TopicPartition[] partitions =
            [.. GetAssignedPartitionsCore(channel.TopicPartition).Where(partition => !IsPositionUnknownCore(partition))];

        if (partitions.Length == 0 || !TryGetStartToken(out _))
            return;

        try
        {
            PauseCore(partitions);
        }
        catch (Exception)
        {
            // E.g. the client started disconnecting: whoever ends the channel goes on, and the records polled from a partition that isn't
            // paused are handled by GetReadingChannelCore
        }
    }

    // Must be called while holding the assignment lock. The start of the next channel resumes the partitions.
    private void PauseCore(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        try
        {
            _pauses.Pause(topicPartitions, PauseReasons.Restart);
        }
        catch (TopicPartitionException)
        {
            // The client doesn't know the partitions being assigned until their callback returns: they have no record to be consumed again
        }
    }

    // Starts the next channel once the processing of the specified one is completed. If the consumer is stopped or the partitions are revoked,
    // whoever starts the consumer or receives the assignment starts the channel instead (see StartMissingChannelsCore).
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task RestartChannelAsync(PartitionChannel channel)
    {
        bool isRestarted = false;

        try
        {
            _logger.LogChannelProcessingLoopStopping(this, channel);

            await channel.Incarnation!.Dead.ConfigureAwait(false);

            lock (_assignmentLock)
            {
                if (_channelsManager.GetChannel(channel.TopicPartition) == channel)
                {
                    ReplaceChannelCore(channel);
                    isRestarted = TryStartChannelCore(channel.TopicPartition);
                }
            }
        }
        catch (Exception ex)
        {
            // Not completed yet if the logger failed
            await channel.Incarnation!.Dead.ConfigureAwait(false);

            if (TryAbandonRestart(channel, out CancellationToken processingToken))
            {
                _logger.LogConsumerStartError(this, ex);
                RequestHandler.RequestReconnect(processingToken);
                return;
            }
        }

        if (!isRestarted && channel.IsRolledBack)
            _logger.LogRollbackRestartSkipped(this);
    }

    // Unregisters the channel whose restart failed, and returns whether the partitions are left without a channel that must be running
    private bool TryAbandonRestart(PartitionChannel channel, out CancellationToken processingToken)
    {
        lock (_assignmentLock)
        {
            _channelsManager.Unregister(channel);

            return TryGetStartToken(out processingToken) &&
                   _channelsManager.GetChannel(channel.TopicPartition) == null &&
                   GetAssignedPartitionsCore(channel.TopicPartition).Count > 0;
        }
    }

    // Must be called while holding the assignment lock. The partitions paused by the user stay paused, and so do the ones paused at their end
    // while catching up that are caught up, since their records don't have to be consumed.
    private void ResumePausedPartitionsCore(IEnumerable<TopicPartition> topicPartitions)
    {
        Dictionary<TopicPartition, PauseReasons> liftedReasons = topicPartitions
            .Where(partition => _pauses.GetReasons(partition) != PauseReasons.None)
            .ToDictionary(
                partition => partition,
                partition => _catchUp.IsPartitionCaughtUp(partition) ? PauseReasons.Restart : PauseReasons.Restart | PauseReasons.End);

        IReadOnlyCollection<TopicPartition> resumedPartitions = _pauses.Resume(liftedReasons);

        foreach (TopicPartition partition in resumedPartitions)
        {
            _logger.LogPartitionResumed(partition, this);
        }
    }

    // The notification runs in its own task: it's triggered by the polling, the reading or the commit, which the disconnect waits for. It
    // isn't tracked by their incarnation for the same reason, nor executed as part of it, for the callbacks to be able to wait for the
    // consumer to be stopped.
    private void NotifyCaughtUp(CatchUpTracker.CaughtUpNotification notification) =>
        DetachedTask.RunAsync(() => OnCaughtUpAsync(notification)).FireAndForget();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task OnCaughtUpAsync(CatchUpTracker.CaughtUpNotification notification)
    {
        _logger.LogConsumerCaughtUp(this);

        // Completed before invoking the callbacks, which may await it
        notification.TaskCompletionSource.TrySetResult();

        try
        {
            await _callbacksInvoker.InvokeAsync<IKafkaConsumerCaughtUpCallback>(callback => callback.OnConsumerCaughtUpAsync(this))
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already logged by the invoker: the consumer is caught up anyway
        }

        // A reconnect started a new catch-up meanwhile
        if (_catchUp.Mode != CatchUpMode.Disconnect || !_catchUp.IsCurrent(notification.Generation))
            return;

        try
        {
            await Client.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogCaughtUpConsumerDisconnectError(this, ex);
        }
    }

    // Must be called while holding the assignment lock. Returns the channel that the message belongs to, or null if the message is outdated: its
    // partition was revoked or lost, or its channel was replaced.
    private PartitionChannel? GetOwnerChannelCore(KafkaOffset offset) =>
        IsNotRevoked(offset.TopicPartition) && !IsLostCore(offset) ? GetSourceChannelCore(offset) : null;

    // Must be called while holding the assignment lock. Whether the partition was lost since the message was read, even if it was assigned
    // again in the meantime. The channel stays registered until the processing of its messages is completed.
    private bool IsLostCore(KafkaOffset offset) => GetSourceChannelCore(offset)?.LostPartitions.Contains(offset.TopicPartition) == true;

    // Must be called while holding the assignment lock. Returns the channel that the message was read by, or null if it was replaced.
    private PartitionChannel? GetSourceChannelCore(KafkaOffset offset) =>
        _channelsManager.GetChannel(offset.TopicPartition) is { } channel &&
        (!offset.HasSourceChannel || offset.BelongsToChannel(channel.InstanceId))
            ? channel
            : null;

    // Must be called while holding the assignment lock. Not if the message is outdated: its partition was lost, or its channel was replaced.
    // Unlike the loss, the revocation waits for the messages being processed, which can still be committed.
    private bool IsCommittableOffsetCore(KafkaOffset offset) => GetSourceChannelCore(offset) != null && !IsLostCore(offset);

    private void StartConsumeLoopHandler()
    {
        _consumeLoopHandler.Start();

        _logger.LogConsumeLoopHandlerStarted(this, _consumeLoopHandler.Id, _consumeLoopHandler.Stopping.Id);
    }

    private async Task WaitUntilConsumeLoopHandlerStopsAsync()
    {
        // The consumer can be started again while waiting, and the property then returns the task of the next loop
        Task stopping = _consumeLoopHandler.Stopping;

        _logger.LogConsumeLoopHandlerStopAwaiting(this, _consumeLoopHandler.Id, stopping.Id);

        await stopping.ConfigureAwait(false);

        _logger.LogConsumeLoopHandlerStopped(this, _consumeLoopHandler.Id, stopping.Id);
    }

    private async Task WaitUntilChannelsManagerStopsAsync()
    {
        _logger.LogChannelsManagerStopAwaiting(this);

        await _channelsStopping.ConfigureAwait(false);

        _logger.LogChannelsManagerStopped(this);
    }

    // Must be called while holding the assignment lock. The messages are resolved, but the offsets committed are the ones of the resolved
    // prefix: never past a message that isn't resolved, and past the specified ones if the later messages are resolved already.
    private void CommitPrefixesCore(IEnumerable<KafkaOffset> offsets)
    {
        KafkaOffset[] committableOffsets = [.. offsets.Where(IsCommittableOffsetCore)];

        if (committableOffsets.Length == 0)
            return;

        // Reported already, unless the consumer is committed directly
        committableOffsets.ForEach(offset => GetSourceChannelCore(offset)!.ResolveRecord(offset));

        TopicPartition[] partitions = [.. committableOffsets.Select(offset => offset.TopicPartition).Distinct()];

        partitions.ForEach(StorePrefixCore);

        // Counted only once its offset is stored: a previous message can hold it back, and the commit wouldn't include it
        _positions.AddCompleted(committableOffsets.FirstOrDefault(offset => !_positions.IsStored(offset)) ?? committableOffsets[0]);
        _messagesSinceCommit += partitions.Sum(_positions.TakeStoredCount);

        // The specified messages might not be the only ones that were resolved (e.g. if their sequence doesn't track them all)
        if (_catchUp.IsTracking)
            CheckCaughtUpCore(Configuration.ProcessPartitionsIndependently ? partitions : _assignedPartitions);

        // The offsets of the partitions being revoked are committed before the callback returns
        if (partitions.Any(IsNotRevoked))
            CommitStoredOffsetsIfNeededCore();
    }

    // Must be called while holding the assignment lock. Returns the offset of the last message before the resolved prefix of each partition,
    // as if the messages being processed were resolved already: never past another message that isn't resolved. The partitions without any
    // message of the context are left out, and so are the ones whose previous messages aren't resolved yet.
    private IEnumerable<KafkaOffset> GetProcessedOffsetsCore(ConsumerPipelineContext context)
    {
        // The chunks of the message that starts a batch belong to its transaction before the message is added to it
        if (context.IsInCanceledSequence() || context.Sequence?.GetRollbackIdentifiers().Count == 0)
            yield break;

        // A sequence can still hold back the message that started it
        KafkaOffset[] ownOffsets = context.Sequence == null
            ? GetOwnOffsets(context)
            : [.. context.Sequence.GetRollbackIdentifiers().Cast<KafkaOffset>()];
        KafkaOffset[] lastOffsets = [.. ownOffsets, .. context.GetCommitIdentifiers().Cast<KafkaOffset>()];
        KafkaOffset[] unresolvedOffsets = [.. context.GetUnresolvedIdentifiers().Cast<KafkaOffset>()];

        // The messages of a stream are committed one by one, but its subscriber has only the context of the first one
        if (context.UnboundedSequence != null && unresolvedOffsets.Length == 0)
        {
            foreach (KafkaOffset offset in GetStreamOffsetsCore(ownOffsets[0]))
            {
                yield return offset;
            }

            yield break;
        }

        foreach (IGrouping<TopicPartition, KafkaOffset> offsets in ownOffsets.Where(IsCommittableOffsetCore)
                     .GroupBy(offset => offset.TopicPartition))
        {
            // The messages after the last one pushed to the subscribers are still held by the (custom) sequence
            long lastOffset = lastOffsets.Where(offset => offset.TopicPartition == offsets.Key).Max(offset => offset.Offset.Value);
            HashSet<long> resolvedOffsets =
            [
                .. unresolvedOffsets.Where(offset => offset.TopicPartition == offsets.Key).Select(offset => offset.Offset.Value)
                    .Where(offset => offset <= lastOffset)
            ];

            if (GetSourceChannelCore(offsets.First())!.GetTracker(offsets.Key)?.GetPrefixIfResolved(resolvedOffsets) is { } prefix &&
                prefix > offsets.Min(offset => offset.Offset.Value))
            {
                yield return new KafkaOffset(offsets.Key, prefix - 1);
            }
        }
    }

    // Must be called while holding the assignment lock. Returns the offset of the last message before the resolved prefix of each partition read
    // by the channel of the message that started the stream.
    private IEnumerable<KafkaOffset> GetStreamOffsetsCore(KafkaOffset firstOffset)
    {
        if (GetSourceChannelCore(firstOffset) is not { } channel)
            yield break;

        foreach (TopicPartition partition in channel.TrackedPartitions.Except(channel.LostPartitions))
        {
            ResolvedPrefixTracker tracker = channel.GetTracker(partition)!;
            Offset prefix = tracker.Prefix;

            if (prefix > tracker.StartOffset)
                yield return new KafkaOffset(partition, prefix - 1);
        }
    }

    // Must be called while holding the assignment lock, for a partition with a registered channel
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private void StorePrefixCore(TopicPartition topicPartition)
    {
        if (_channelsManager.GetChannel(topicPartition)!.GetTracker(topicPartition) is not { } tracker)
            return;

        Offset prefix = tracker.Prefix;

        if (!_positions.MustStorePrefix(topicPartition, prefix, tracker.StartOffset))
            return;

        TopicPartitionOffset offset = new(topicPartition, prefix);

        _logger.LogOffsetStoring(this, offset);

        try
        {
            Client.StoreOffset(offset);
        }
        catch (Exception ex)
        {
            // The message is processed anyway. The offset is stored together with the next one of the partition.
            _logger.LogConsumerCommitError(this, [new KafkaOffset(topicPartition, prefix - 1)], ex);
            return;
        }

        _positions.SetStoredPrefix(topicPartition, prefix);
        _committer.OnOffsetStoredCore(offset);
    }

    // Must be called while holding the assignment lock
    private void CommitStoredOffsetsIfNeededCore()
    {
        // Never requested if the offsets aren't committed, or if that's left to the auto-commit
        if (Configuration.CommitOffsetEach == null || _messagesSinceCommit < Configuration.CommitOffsetEach)
            return;

        _messagesSinceCommit = 0;
        _committer.RequestCommitCore();
    }

    private bool IsNotRevoked(TopicPartition topicPartition) => !_revokedPartitions.Contains(topicPartition);

    // Must be called while holding the assignment lock
    private void ForgetCommitsCore(TopicPartition topicPartition)
    {
        _positions.ForgetSoughtOffset(topicPartition);
        ForgetHeldResultCore(topicPartition);
    }

    // Must be called while holding the assignment lock
    private void ForgetHeldResultCore(TopicPartition topicPartition)
    {
        _heldResults.Remove(topicPartition);
        _channelsManager.GetChannel(topicPartition)?.UnreadEnds.TryRemove(topicPartition, out _);
    }

    // Must be called while holding the assignment lock, once the channel is dead. The client reports the end of a partition again only if
    // the partition is paused or sought, which isn't possible while its position isn't known.
    private void ReplaceChannelCore(PartitionChannel channel)
    {
        _channelsManager.Unregister(channel);

        foreach ((TopicPartition topicPartition, ConsumeResult<byte[]?, byte[]?> endOfPartition) in channel.UnreadEnds)
        {
            if (IsPositionUnknownCore(topicPartition))
                _heldResults.TryAdd(topicPartition, endOfPartition);
        }

        if (Client.Status != ClientStatus.Initialized)
            return;

        HashSet<TopicPartition> partitions = GetAssignedPartitionsCore(channel.TopicPartition);

        // Nothing is left to be consumed before the end, except for the records that were waiting for other ones. They are left to the next
        // connection, if the partition must be paused at its end, or consumed again without having to be waited for. Not if the partition
        // wasn't read up to its end: the records of the other partitions that were still in the channel might be the ones they are waiting
        // for.
        foreach (TopicPartition topicPartition in partitions.Where(channel.PartitionsReadToEnd.Contains))
        {
            if (_catchUp.GetRemainingEnd(topicPartition) is { } endOffset &&
                IsCaughtUpCore(topicPartition, endOffset, out bool isAnyRecordWaiting) &&
                isAnyRecordWaiting)
            {
                TryPauseAtEndCore(topicPartition);
                _catchUp.MarkCaughtUp(topicPartition);
            }
        }

        // Nothing skipped by a seek to the end is being processed anymore
        CheckCaughtUpCore(partitions);
    }

    // Must be called while holding the assignment lock. No record was polled since the partition was assigned or sought to an offset that the
    // client looks up in the background, and the lookup might not be completed yet.
    private bool IsPositionUnknownCore(TopicPartition topicPartition) =>
        _positions.GetPosition(topicPartition) is not { IsSpecial: false };

    // Must be called while holding the assignment lock
    private void ForgetReleasedPartitionsCore(HashSet<TopicPartition> releasedPartitions)
    {
        // With the eager protocol the native consumer unassigns every partition, including the ones that a callback added to the
        // assignment, which aren't listed
        if (IsCooperative)
            _assignedPartitions.ExceptWith(releasedPartitions);
        else
            _assignedPartitions.Clear();
    }
}
