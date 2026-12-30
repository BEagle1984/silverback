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
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <inheritdoc cref="Consumer{TIdentifier}" />
public class KafkaConsumer : Consumer<KafkaOffset>, IKafkaConsumer, ICumulativeCommitConsumer, IChunkAssemblingConsumer
{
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
    // MovePositionCore)
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _restartOffsets = [];

    // The ends of partition returned while the position isn't known, because the client is looking it up in the background, until a channel can
    // take them. They aren't reported again like the others, since both pausing and seeking the partition would start the lookup over, and
    // skip the records produced in the meantime.
    private readonly Dictionary<TopicPartition, ConsumeResult<byte[]?, byte[]?>> _heldResults = [];

    private readonly PartitionPauses _pauses;

    // The prefix of each partition whose commit failed, when a client side offset store is used: the offsets are stored before committing,
    // so the rollback must not consume the records before it again
    private readonly Dictionary<TopicPartition, Offset> _commitFailedPrefixes = [];

    // Whether the client must reconnect before the assignment is read. Guarded by the assignment lock. The request alone isn't
    // enough: a stop supersedes it, and the consumer can then be started again with the same connection.
    private bool _mustReconnect;

    private Task _channelsStopping = Task.CompletedTask;

    private int _messagesSinceCommit;

    private bool _isAnyOffsetStoredSinceCommit;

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
        _catchUp = new CatchUpTracker(configuration.CatchUpMode, configuration.IsStaticAssignment, _positions);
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

            // A partition whose channel is being restarted is resumed by the next channel
            _pauses.Resume(partitions.Distinct().ToDictionary(partition => partition, _ => PauseReasons.User | PauseReasons.End));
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
        if (IsCooperative)
            _catchUp.AddPartitions(topicPartitions);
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
            // only. Once the consumer is caught up, the partitions paused at their end stay paused until it's disconnected.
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
            _revokedPartitions.UnionWith(revokedPartitions);
            channels = EndReleasedChannelsCore(revokedPartitions);
        }

        RevertConnectedStatus();

        // Only after the reading was canceled, not to process another message once the delays are interrupted
        channels.ForEach(channel => channel.Incarnation!.CancelDelays());

        // The next owner of the partitions can process their messages as soon as this callback returns: what's completed until then is still
        // committed. Never hold the assignment lock while waiting for the processing.
        Task.WhenAll(channels.Select(channel => channel.Incarnation!.Dead)).SafeWait();

        lock (_assignmentLock)
        {
            if (!Configuration.EnableAutoCommit)
                Client.Commit();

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
    ///     them already: nothing is waited for or committed, and the messages still being processed can't be committed or stored anymore, not
    ///     even if the partitions are assigned again.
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

            // Not left to their restart, which might still be loading the stored offsets
            foreach (PartitionChannel channel in channels.Where(channel => channel.Incarnation!.Dead.IsCompleted))
            {
                if (GetAssignedPartitionsCore(channel.TopicPartition).Count == 0)
                    _channelsManager.Unregister(channel);
            }
        }

        RevertConnectedStatus();

        // For the partitions to be read again sooner, if they are assigned again. Only after the reading was canceled, not to process another
        // message once the delays are interrupted.
        channels.ForEach(channel => channel.Incarnation!.CancelDelays());
    }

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
    ///     The result returned by a previous poll that must be dispatched now instead of polling, or <c>null</c>.
    /// </returns>
    internal ConsumeResult<byte[]?, byte[]?>? PrepareToPoll()
    {
        lock (_assignmentLock)
        {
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

    // Must be called while holding the assignment lock. The partition doesn't need to be consumed any further before disconnecting.
    internal void PauseAtEndCore(TopicPartition topicPartition)
    {
        // A revoked partition is reached only if the revocation races with a reader checking the last record before the end, outside
        // the assignment lock
        if (_catchUp.Mode != CatchUpMode.Disconnect || !IsNotRevoked(topicPartition) || Client.Status != ClientStatus.Initialized)
        {
            return;
        }

        _pauses.Pause([topicPartition], PauseReasons.End);
    }

    // Called by the channel reader after a record (or the end of the partition, with a null offset) is read, while catching up. The
    // last record before the end completes the pending batches, which otherwise wouldn't complete until full or until their max wait
    // time elapses. The end of the partition counts only the first time it's reported, not when the records are consumed again (e.g.
    // after a rollback or a restart), so the last record is checked as well, also to pause the partition again.
    // All records before the end are dispatched by then: the ones that aren't committed yet are either held by the sequences in the
    // store (being processed, or pending because they don't complete at the end) or not part of any sequence (e.g. filtered out or
    // unhandled in a batch), and therefore committed at once or together with the sequence before them. The end is moved to the last
    // record that has to be processed, but before any sequence that doesn't complete: the partition is caught up once a stream is read,
    // or once the records before an incomplete chunked message are committed.
    // The reader of an ending channel may still be running: it's ignored, since the records are consumed again by the next channel.
    internal async ValueTask OnRecordReadAsync(PartitionChannel channel, TopicPartition topicPartition, Offset? offset)
    {
        Guid channelInstanceId = channel.InstanceId;
        ISequenceStore sequenceStore = channel.SequenceStore;

        if (!_catchUp.IsLastRecordBeforeEnd(topicPartition, channelInstanceId, offset))
            return;

        if (offset != null)
        {
            lock (_assignmentLock)
            {
                if (IsReadingCore(channel, topicPartition))
                    PauseAtEndCore(topicPartition);
            }
        }

        foreach (BatchSequence batchSequence in sequenceStore.GetPendingSequences().OfType<BatchSequence>())
        {
            await batchSequence.CompleteEarlyAsync().ConfigureAwait(false);
        }

        // A shared channel streams the records of all its endpoints, since they must all use the same batch settings
        IReadOnlyCollection<ISequence> pendingSequences = sequenceStore.GetPendingSequences(includeUnbounded: true);
        bool isStreaming = pendingSequences.Any(sequence => sequence is UnboundedSequence);

        // A batch still pending is being aborted (e.g. a subscriber failed before it could be completed): the outcome is tracked via
        // its commit or rollback
        if (!isStreaming && pendingSequences.Any(sequence => sequence is BatchSequence))
            return;

        long? lastOffset = GetLastCommittableOffset(topicPartition, sequenceStore, pendingSequences);

        lock (_assignmentLock)
        {
            // A rollback (registered before its sequence leaves the store) or a revocation replays the records: the uncommitted ones
            // aren't the ones that will never be committed. So does a requested stop or reconnection, even if not begun yet.
            if (!TryGetStartToken(out _) || !IsNotRevoked(topicPartition) || !IsReadingCore(channel, topicPartition))
                return;

            if (isStreaming)
                NotifyIfCaughtUp(_catchUp.MarkCaughtUp(topicPartition));
            else if (lastOffset != null)
                NotifyIfCaughtUp(_catchUp.MoveEndBefore(topicPartition, lastOffset.Value + 1));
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
            try
            {
                CommitPrefixesCore(brokerMessageIdentifiers);
            }
            catch (Exception) when (Configuration.ClientSideOffsetStore != null)
            {
                foreach (TopicPartition partition in brokerMessageIdentifiers.Where(IsCommittableOffsetCore)
                             .Select(offset => offset.TopicPartition)
                             .Distinct())
                {
                    if (_channelsManager.GetChannel(partition)!.GetTracker(partition) is { } tracker)
                        _commitFailedPrefixes[partition] = tracker.Prefix;
                }

                throw;
            }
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

    private static IEnumerable<long?> GetPartitionOffsets(
        IEnumerable<ISequence> sequences,
        TopicPartition topicPartition,
        Func<ISequence, IEnumerable<IBrokerMessageIdentifier>> getIdentifiers) =>
        sequences
            .SelectMany(getIdentifiers)
            .OfType<KafkaOffset>()
            .Where(offset => offset.TopicPartition == topicPartition && !offset.IsSpecial)
            .Select(offset => (long?)offset.Offset.Value);

    // Returns the last offset of the partition that will be committed: the highest one already committed, or held by the sequences in the
    // store (being processed) before the first sequence that doesn't complete (e.g. an incomplete chunked message). The offsets held from
    // there on don't count, because nothing is committed past the incomplete sequence. The incomplete chunked messages collected in memory
    // aren't sequences, but nothing is committed past them either.
    private long? GetLastCommittableOffset(
        TopicPartition topicPartition,
        ISequenceStore sequenceStore,
        IReadOnlyCollection<ISequence> pendingSequences)
    {
        long? firstIncompleteOffset = GetPartitionOffsets(pendingSequences, topicPartition, sequence => sequence.GetRollbackIdentifiers())
            .Min();
        long? lastInFlightOffset = GetPartitionOffsets(sequenceStore, topicPartition, sequence => sequence.GetCommitIdentifiers())
            .Where(offset => firstIncompleteOffset == null || offset < firstIncompleteOffset)
            .Max();

        // Read after the sequences in the store: a sequence committed and removed from the store meanwhile is reflected here
        long? lastCommittedOffset = _positions.GetPosition(topicPartition) is { IsSpecial: false } position ? position.Value - 1 : null;

        return new[] { lastInFlightOffset, lastCommittedOffset }.Max();
    }

    // The native consumer is about to be (re)created: nothing tracked before can be consumed again from it, the new consumer resumes from the
    // committed offsets and none of its partitions is paused. Not once it's connected, since another thread could have started consuming
    // already.
    private ValueTask OnClientConnectingAsync(BrokerClient client)
    {
        lock (_assignmentLock)
        {
            _positions.Clear();
            _pauses.Clear();
            _commitFailedPrefixes.Clear();
            _heldResults.Clear();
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
            TrackEndOfPartitionCore(heldResult.TopicPartition);
        }

        return channel;
    }

    // Must be called while holding the assignment lock, with a record of the position that was sought to, which no channel started from yet. The
    // next channel seeks to it, or to the preceding one that was left to it already.
    private void LeaveRecordToNextChannelCore(ConsumeResult<byte[]?, byte[]?> consumeResult, Offset soughtOffset)
    {
        if (soughtOffset.Value < 0)
            _positions.Seek(consumeResult.TopicPartitionOffset);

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
            return true;

        // An old end of partition, if taken for the new one, would complete the catch-up before the replay, and an old record can have set the
        // position too, if the partition was sought while the client was returning it. Seeking to the beginning again leads to the same
        // record or end of partition, whether the lookup was completed or not.
        Client.Seek(soughtOffset);

        return false;
    }

    // Must be called while holding the assignment lock, before a channel can take the result. Returns false if it's a record whose offset went
    // back: the position was moved to it and the client returns it again.
    private bool TryTrackPolledResultCore(ConsumeResult<byte[]?, byte[]?> consumeResult)
    {
        if (consumeResult.IsPartitionEOF)
        {
            TrackEndOfPartitionCore(consumeResult.TopicPartition);
            return true;
        }

        if (_positions.GetTracker(consumeResult.TopicPartition) is { } tracker && consumeResult.Offset < tracker.ExpectedOffset)
        {
            _logger.LogOffsetWentBack(consumeResult.TopicPartitionOffset, tracker.ExpectedOffset.Value, this);

            if (tracker.IsPolled)
            {
                MovePositionCore(consumeResult.TopicPartitionOffset);
                return false;
            }

            // No previous record is being processed
            _positions.StartOver(consumeResult.TopicPartitionOffset);
        }

        _positions.Track(consumeResult.TopicPartitionOffset);
        _catchUp.OnRecordPolled(consumeResult.TopicPartitionOffset);

        return true;
    }

    // Must be called while holding the assignment lock. The end of partition is a position, not a record to be consumed again after a restart.
    private void TrackEndOfPartitionCore(TopicPartition topicPartition)
    {
        bool isPositionUnknown = IsPositionUnknownCore(topicPartition);

        // Not its actual offset: the end might precede the lookup
        if (isPositionUnknown)
            _positions.SetEnd(topicPartition);

        OnEndOfPartitionPolledCore(topicPartition);

        // The end might have been reached already before the partition was sought
        if (isPositionUnknown)
            NotifyIfCaughtUp(_catchUp.CheckPartition(topicPartition));
    }

    // Must be called while holding the assignment lock
    private void OnEndOfPartitionPolledCore(TopicPartition topicPartition)
    {
        (bool isEndReached, CatchUpTracker.CaughtUpNotification? notification) = _catchUp.OnEndOfPartitionPolled(topicPartition);

        if (isEndReached)
            PauseAtEndCore(topicPartition);

        NotifyIfCaughtUp(notification);
    }

    // Requires a reconnection if the messages that any of the assigned partitions had before being lost might still be being processed, and
    // storing their offsets. Returns whether a reconnection is required, also by a previous failure. A dead channel can still be registered
    // while its restart loads the stored offsets.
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

        NotifyIfCaughtUp(_catchUp.RetainPartitions(_assignedPartitions));

        return channels;
    }

    // Must be called while holding the assignment lock
    private void StartReadingAssignmentCore()
    {
        _revokedPartitions.ExceptWith(_assignedPartitions);

        NotifyIfCaughtUp(_catchUp.StartReading(_assignedPartitions));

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

    // Must be called while holding the assignment lock. The channels that are still ending are left to their restart.
    private void StartMissingChannelsCore(IEnumerable<TopicPartition> topicPartitions)
    {
        foreach (TopicPartition topicPartition in topicPartitions)
        {
            // Not left to its restart, which might still be loading the stored offsets
            if (_channelsManager.GetChannel(topicPartition) is { IsStoppedAndDead: true } stoppedChannel)
                ReplaceChannelCore(stoppedChannel);

            if (_channelsManager.GetChannel(topicPartition) == null)
                TryStartChannelCore(topicPartition);
        }
    }

    // Must be called while holding the assignment lock, when no channel is registered for the partition. The ended channel is specified only
    // when it's being replaced.
    private bool TryStartChannelCore(
        TopicPartition topicPartition,
        PartitionChannel? endedChannel = null,
        StoredOffsetsLoader? storedOffsetsLoader = null)
    {
        HashSet<TopicPartition> partitions = GetAssignedPartitionsCore(topicPartition);

        if (partitions.Count == 0 || !TryGetStartToken(out CancellationToken processingToken))
            return false;

        // After a stop, the channel starts as if there were no previous one. Checked after reading the token, which can be the one of the
        // following start.
        if (endedChannel is { IsStopRequested: true })
            storedOffsetsLoader = null;

        foreach (TopicPartition partition in partitions)
        {
            if (_positions.GetSoughtOffset(partition) is { } soughtOffset)
            {
                StartFromSoughtOffsetCore(new TopicPartitionOffset(partition, soughtOffset));
                continue;
            }

            if (_positions.GetTracker(partition)?.RestartOffset is not { } firstOffset)
            {
                // Nothing to be consumed again: the failed commit is outdated and must not affect the next restarts
                _commitFailedPrefixes.Remove(partition);

                continue;
            }

            TopicPartitionOffset restartOffset = new(partition, firstOffset);

            if (storedOffsetsLoader != null)
                restartOffset = SkipStoredOffsetsCore(restartOffset, storedOffsetsLoader);

            SeekCore(restartOffset);
            _positions.Restart(restartOffset);
            _restartOffsets[partition] = restartOffset;

            if (restartOffset.Offset != firstOffset)
                NotifyIfCaughtUp(_catchUp.CheckPartition(partition));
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

        _commitFailedPrefixes.Remove(topicPartition);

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
        _restartOffsets[topicPartition] = topicPartitionOffset;
        ForgetHeldResultCore(topicPartition);

        // Even if the channel is ending already, for its processing not to be waited for longer than necessary
        if (_channelsManager.GetChannel(topicPartition) is { } channel)
        {
            channel.Incarnation!.NotifyRepositioned();
            EndChannelCore(channel);
            CancelIncarnationCoreAsync(channel.Incarnation).FireAndForget();
        }

        NotifyIfCaughtUp(_catchUp.CheckPartition(topicPartition));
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
        bool wasPaused = _pauses.GetReasons(topicPartition).HasFlag(PauseReasons.Restart);

        // Paused until a channel is started from the new position, except for the offsets that the client looks up in the background: until
        // then, pausing or resuming the partition would start the lookup over and skip the records produced in the meantime. In that case the
        // first polled record pauses it, if no channel can take it.
        bool mustBePaused = topicPartitionOffset.Offset.Value >= 0;

        // Before seeking, because pausing the partition afterwards could undo the seek (see PartitionPauses)
        if (mustBePaused != wasPaused)
            SetRestartPauseCore(topicPartition, mustBePaused);

        try
        {
            Client.Seek(topicPartitionOffset);
        }
        catch (Exception) when (mustBePaused != wasPaused)
        {
            try
            {
                SetRestartPauseCore(topicPartition, wasPaused);
            }
            catch (Exception)
            {
                // The client is disconnected
            }

            throw;
        }
    }

    // Must be called while holding the assignment lock
    private void SetRestartPauseCore(TopicPartition topicPartition, bool isPaused)
    {
        if (isPaused)
            _pauses.Pause([topicPartition], PauseReasons.Restart);
        else
            _pauses.Resume(new Dictionary<TopicPartition, PauseReasons> { [topicPartition] = PauseReasons.Restart });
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
        StoredOffsetsLoader? storedOffsetsLoader = null;
        bool isRestarted = false;

        try
        {
            _logger.LogChannelProcessingLoopStopping(this, channel);

            await channel.Incarnation!.Dead.ConfigureAwait(false);

            // Loaded before taking the lock again, since the store is usually a database
            if (HasFailedCommit(channel))
            {
                storedOffsetsLoader = new StoredOffsetsLoader(_offsetStoreFactory, Configuration, ServiceProvider);
                storedOffsetsLoader.LoadStoredOffsets();
            }

            lock (_assignmentLock)
            {
                if (_channelsManager.GetChannel(channel.TopicPartition) == channel)
                {
                    ReplaceChannelCore(channel);
                    isRestarted = TryStartChannelCore(channel.TopicPartition, channel, storedOffsetsLoader);
                }
            }
        }
        catch (Exception ex)
        {
            // Not completed yet if the logger failed
            await channel.Incarnation!.Dead.ConfigureAwait(false);

            // The next start replaces the channel stopped while loading the stored offsets, which it doesn't need. Checked after reading the
            // token, which is outdated if the channel is stopped later.
            if (TryAbandonRestart(channel, out CancellationToken processingToken) &&
                !(channel.IsStopRequested && storedOffsetsLoader is { IsLoaded: false }))
            {
                _logger.LogConsumerStartError(this, ex);
                RequestHandler.RequestReconnect(processingToken);
                return;
            }
        }

        if (!isRestarted && channel.IsRolledBack)
            _logger.LogRollbackRestartSkipped(this);
    }

    private bool HasFailedCommit(PartitionChannel channel)
    {
        lock (_assignmentLock)
        {
            return !channel.IsStopRequested && TryGetStartToken(out _) &&
                   GetAssignedPartitionsCore(channel.TopicPartition)
                       .Any(partition => _commitFailedPrefixes.ContainsKey(partition) && _positions.GetSoughtOffset(partition) == null);
        }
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

    // Must be called while holding the assignment lock. After a failed commit the records in the client side offset store are already
    // processed: like when reassigning the partition, they must not be consumed again. This doesn't apply to the other rollbacks, where
    // an offset may be stored by a subscriber while the processing failed afterwards, and the message must be retried: the rollback of
    // a later record is one of those, even if the failed commit wasn't rolled back (e.g. an error policy committed it again). A stored
    // offset past the failed commit comes from before the position went back, and isn't replaced yet.
    private TopicPartitionOffset SkipStoredOffsetsCore(TopicPartitionOffset offset, StoredOffsetsLoader storedOffsetsLoader)
    {
        if (!_commitFailedPrefixes.Remove(offset.TopicPartition, out Offset failedPrefix) || failedPrefix <= offset.Offset)
            return offset;

        TopicPartitionOffset storedOffset = storedOffsetsLoader.ApplyStoredOffset(offset);

        return storedOffset.Offset > failedPrefix ? offset : storedOffset;
    }

    // Must be called while holding the assignment lock. The partitions paused by the user stay paused, and so do the ones paused at their end
    // while catching up that are caught up, since their records don't have to be consumed.
    private void ResumePausedPartitionsCore(IEnumerable<TopicPartition> topicPartitions)
    {
        IReadOnlyCollection<TopicPartition> resumedPartitions = _pauses.Resume(
            topicPartitions
                .Where(partition => _pauses.GetReasons(partition) != PauseReasons.None)
                .ToDictionary(
                    partition => partition,
                    partition => _catchUp.IsPartitionCaughtUp(partition) ? PauseReasons.Restart : PauseReasons.Restart | PauseReasons.End));

        foreach (TopicPartition partition in resumedPartitions)
        {
            _logger.LogPartitionResumed(partition, this);
        }
    }

    // Must be called while holding the assignment lock
    private bool IsReadingCore(PartitionChannel channel, TopicPartition topicPartition) =>
        !channel.IsEnding && _channelsManager.GetChannel(topicPartition) == channel;

    // The notification runs in its own task: it's triggered by the polling, the reading or the commit, which the disconnect waits for. It
    // isn't tracked by their incarnation for the same reason, nor executed as part of it, for the callbacks to be able to wait for the
    // consumer to be stopped.
    private void NotifyIfCaughtUp(CatchUpTracker.CaughtUpNotification? notification)
    {
        if (notification != null)
            DetachedTask.RunAsync(() => OnCaughtUpAsync(notification)).FireAndForget();
    }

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
        _logger.LogConsumeLoopHandlerStopAwaiting(this, _consumeLoopHandler.Id, _consumeLoopHandler.Stopping.Id);

        await _consumeLoopHandler.Stopping.ConfigureAwait(false);

        _logger.LogConsumeLoopHandlerStopped(this, _consumeLoopHandler.Id, _consumeLoopHandler.Stopping.Id);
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

        foreach (TopicPartition partition in partitions)
        {
            // The offsets of the partitions being revoked are committed before the callback returns
            _isAnyOffsetStoredSinceCommit |= StorePrefixCore(partition) && IsNotRevoked(partition);
        }

        // Counted only once its offset is stored: a previous message can hold it back, and the commit wouldn't include it
        _positions.AddCompleted(committableOffsets.FirstOrDefault(offset => !_positions.IsStored(offset)) ?? committableOffsets[0]);
        _messagesSinceCommit += partitions.Sum(_positions.TakeStoredCount);

        // Before committing, since the callback invoked by the client can wait for the catch-up
        partitions.ForEach(partition => NotifyIfCaughtUp(_catchUp.CheckPartition(partition)));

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

    // Must be called while holding the assignment lock, for a partition with a registered channel. Returns whether there was anything to store.
    private bool StorePrefixCore(TopicPartition topicPartition)
    {
        if (_channelsManager.GetChannel(topicPartition)!.GetTracker(topicPartition) is not { } tracker)
            return false;

        Offset prefix = tracker.Prefix;

        if (!_positions.MustStorePrefix(topicPartition, prefix, tracker.StartOffset))
            return false;

        TopicPartitionOffset offset = new(topicPartition, prefix);

        _logger.LogOffsetStoring(this, offset);
        Client.StoreOffset(offset);

        _positions.SetStoredPrefix(topicPartition, prefix);

        return true;
    }

    // Must be called while holding the assignment lock
    private void CommitStoredOffsetsIfNeededCore()
    {
        // The offsets of the messages completed at the same time are stored together: the last commit might have included them already
        if (Configuration.EnableAutoCommit || !_isAnyOffsetStoredSinceCommit || _messagesSinceCommit < Configuration.CommitOffsetEach)
            return;

        // Even if the commit fails: only its callback can throw, once the offsets are committed
        _messagesSinceCommit = 0;
        _isAnyOffsetStoredSinceCommit = false;

        Client.Commit();
    }

    private bool IsNotRevoked(TopicPartition topicPartition) => !_revokedPartitions.Contains(topicPartition);

    // Must be called while holding the assignment lock
    private void ForgetCommitsCore(TopicPartition topicPartition)
    {
        _commitFailedPrefixes.Remove(topicPartition);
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
