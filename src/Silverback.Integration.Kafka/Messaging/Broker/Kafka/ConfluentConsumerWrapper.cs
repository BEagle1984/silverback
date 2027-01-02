// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

internal class ConfluentConsumerWrapper : BrokerClient, IConfluentConsumerWrapper
{
    private const string NotConnectedMessage = "The consumer is not connected.";

    private static readonly TimeSpan LeaveGroupPollTimeout = TimeSpan.FromMilliseconds(100);

    private readonly IKafkaOffsetStoreFactory _offsetStoreFactory;

    private readonly IServiceProvider _serviceProvider;

    private readonly ISilverbackLogger _logger;

    private readonly IConfluentConsumerBuilder _consumerBuilder;

    private readonly IConfluentAdminClientFactory _adminClientFactory;

    // Guards the native calls that can run concurrently with the disconnect, which releases the native consumer
    private readonly System.Threading.Lock _confluentConsumerLock = new();

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private IConsumer<byte[]?, byte[]?>? _confluentConsumer;

    private int _disconnectingThreadId;

    // The native calls in progress that wait for the broker, and the signal set by the last of them for the disconnect
    private int _blockingCallsCount;

    private TaskCompletionSource? _blockingCallsCompletion;

    private IAdminClient? _adminClient;

    public ConfluentConsumerWrapper(
        string name,
        IConfluentConsumerBuilder consumerBuilder,
        KafkaConsumerConfiguration configuration,
        IConfluentAdminClientFactory adminClientFactory,
        IBrokerClientCallbacksInvoker brokerClientCallbacksInvoker,
        IKafkaOffsetStoreFactory offsetStoreFactory,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ISilverbackLogger logger)
        : base(name, timeProvider, logger)
    {
        Configuration = Check.NotNull(configuration);
        Check.NotNull(brokerClientCallbacksInvoker);
        _offsetStoreFactory = Check.NotNull(offsetStoreFactory);
        _serviceProvider = Check.NotNull(serviceProvider);
        _logger = Check.NotNull(logger);

        _consumerBuilder = Check.NotNull(consumerBuilder)
            .SetConfig(configuration.ToConfluentConfig())
            .SetEventsHandlers(this, brokerClientCallbacksInvoker, _logger);
        _adminClientFactory = Check.NotNull(adminClientFactory);
    }

    public KafkaConsumerConfiguration Configuration { get; }

    public IReadOnlyList<TopicPartition> Assignment
    {
        get
        {
            lock (_confluentConsumerLock)
            {
                return (IReadOnlyList<TopicPartition>?)GetConfluentConsumerOrDefault()?.Assignment ?? [];
            }
        }
    }

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    public KafkaConsumer Consumer
    {
        get => field ?? throw new InvalidOperationException("The consumer is not initialized yet.");
        set => field = Check.NotNull(value);
    }

    // Bounds the polls running the rebalance callbacks and leaving the group before closing, in case the group is never left
    internal TimeSpan LeaveGroupTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public IConsumerGroupMetadata GetConsumerGroupMetadata()
    {
        if (Status != ClientStatus.Initialized)
            throw new InvalidOperationException(NotConnectedMessage);

        lock (_confluentConsumerLock)
        {
            return GetConfluentConsumer().ConsumerGroupMetadata;
        }
    }

    public ConsumeResult<byte[]?, byte[]?>? Consume(TimeSpan timeout)
    {
        // The consume loop is stopped only after the status has changed to Disconnecting
        if (Status == ClientStatus.Disconnected)
            throw new InvalidOperationException(NotConnectedMessage);

        if (_confluentConsumer == null)
            throw new InvalidOperationException("The underlying consumer is not initialized.");

        // Not synchronized: only the consume loop polls and it's stopped before disconnecting. The poll blocks and runs the
        // rebalance callbacks, which wait for the processing, so it must never hold the lock.
        return _confluentConsumer.Consume(timeout);
    }

    public void StoreOffset(TopicPartitionOffset topicPartitionOffset)
    {
        if (Status is not (ClientStatus.Initialized or ClientStatus.Disconnecting))
            throw new InvalidOperationException(NotConnectedMessage);

        lock (_confluentConsumerLock)
        {
            GetConfluentConsumer().StoreOffset(topicPartitionOffset);
        }
    }

    public CommittedOffsets Commit() => CommitCore(confluentConsumer => confluentConsumer.Commit());

    public CommittedOffsets Commit(IReadOnlyCollection<TopicPartitionOffset> offsets)
    {
        // Copied for the same reason as in OffsetsForTimes, and to report exactly what was committed
        TopicPartitionOffset[] offsetsToCommit = [.. offsets];

        return CommitCore(confluentConsumer =>
        {
            // Unlike for a parameterless commit, librdkafka doesn't check whether the assignment was lost. If the member id was cleared with
            // it, the broker can fence a static member (group.instance.id) that commits, which is a fatal error. Otherwise it only refuses
            // the commit.
            if (!Configuration.IsStaticAssignment && string.IsNullOrEmpty(confluentConsumer.MemberId))
                throw new KafkaException(ErrorCode.Local_AssignmentLost);

            confluentConsumer.Commit(offsetsToCommit);

            return offsetsToCommit;
        });
    }

    public void Seek(TopicPartitionOffset topicPartitionOffset)
    {
        if (Status is not (ClientStatus.Initialized or ClientStatus.Disconnecting))
            throw new InvalidOperationException(NotConnectedMessage);

        lock (_confluentConsumerLock)
        {
            GetConfluentConsumer().Seek(topicPartitionOffset);
        }
    }

    public void Pause(IEnumerable<TopicPartition> partitions)
    {
        if (Status is not (ClientStatus.Initialized or ClientStatus.Disconnecting))
            throw new InvalidOperationException(NotConnectedMessage);

        lock (_confluentConsumerLock)
        {
            GetConfluentConsumer().Pause(partitions);
        }
    }

    public void Resume(IEnumerable<TopicPartition> partitions)
    {
        if (Status != ClientStatus.Initialized)
            throw new InvalidOperationException(NotConnectedMessage);

        lock (_confluentConsumerLock)
        {
            GetConfluentConsumer().Resume(partitions);
        }
    }

    public IReadOnlyList<TopicPartitionOffset> OffsetsForTimes(IEnumerable<TopicPartitionTimestamp> timestampsToSearch, TimeSpan timeout)
    {
        if (Status != ClientStatus.Initialized)
            throw new InvalidOperationException(NotConnectedMessage);

        // Copied before the call, because the enumeration can run user code and a disconnection waits for the call to complete
        TopicPartitionTimestamp[] timestamps = [.. timestampsToSearch];

        return InvokeBlocking(confluentConsumer => confluentConsumer.OffsetsForTimes(timestamps, timeout));
    }

    public Offset GetPosition(TopicPartition topicPartition)
    {
        if (Status is not (ClientStatus.Initialized or ClientStatus.Disconnecting))
            throw new InvalidOperationException(NotConnectedMessage);

        lock (_confluentConsumerLock)
        {
            return GetConfluentConsumer().Position(topicPartition);
        }
    }

    protected override async ValueTask ConnectCoreAsync()
    {
        IConsumer<byte[]?, byte[]?> confluentConsumer = _consumerBuilder.Build();
        _confluentConsumer = confluentConsumer;

        try
        {
            if (Configuration.IsStaticAssignment)
                await PerformStaticAssignmentAsync().ConfigureAwait(false);
            else
                Subscribe();
        }
        catch
        {
            // The failed connection isn't disconnected, so the native consumer is released here. It doesn't need to be closed, since it
            // hasn't polled yet: it hasn't joined the group nor consumed anything.
            Task blockingCallsCompletion;

            lock (_confluentConsumerLock)
            {
                _confluentConsumer = null;
                blockingCallsCompletion = GetBlockingCallsCompletionAsync();
            }

            // E.g. a lookup that found the client connected, before it was disconnected and connected again
            await blockingCallsCompletion.ConfigureAwait(false);

            confluentConsumer.Dispose();

            throw;
        }
    }

    protected override async ValueTask DisconnectCoreAsync()
    {
        try
        {
            try
            {
                // While the other threads can still use the native consumer, since a commit might be in progress. Nothing is processed
                // anymore, unless the consumer was disposed before its client.
                Consumer.CommitStoredOffsets();
            }
            finally
            {
                Release();
            }
        }
        finally
        {
            // Including the ones of the commits made while closing
            await Consumer.WaitForCommitNotificationsAsync().ConfigureAwait(false);
        }
    }

    private void Release()
    {
        IConsumer<byte[]?, byte[]?> confluentConsumer;
        Task blockingCallsCompletion;

        // Close also releases the native handle, but neither it nor leaving the group can hold the lock: they run the revocation
        // callbacks, which wait for the processing, which may commit from other threads. Instead, from here on only this thread may use
        // the native consumer: the native calls in progress complete first and the calls from the other threads fail without reaching it.
        lock (_confluentConsumerLock)
        {
            if (_confluentConsumer == null)
                return;

            confluentConsumer = _confluentConsumer;
            _disconnectingThreadId = Environment.CurrentManagedThreadId;
            blockingCallsCompletion = GetBlockingCallsCompletionAsync();
        }

        // Without awaiting, since the disconnecting thread is the only one that can use the native consumer from here on
        blockingCallsCompletion.SafeWait();

        try
        {
            if (!Configuration.IsStaticAssignment)
                PrepareClose(confluentConsumer);

            confluentConsumer.Close();
        }
        finally
        {
            lock (_confluentConsumerLock)
            {
                _confluentConsumer = null;
                _disconnectingThreadId = 0;
            }

            // The assignment ends with the native consumer: a static one isn't revoked, and Close might have failed
            Consumer.ResetAssignment([]);

            // No other thread can reach the native consumer anymore (it's a no-op unless Close failed)
            confluentConsumer.Dispose();
        }
    }

    // Close runs the pending rebalance callbacks while the consumer is terminating, when librdkafka can hang on an assignment and
    // Confluent.Kafka rejects a changed one: they are run before, polling while the group is still alive.
    // A dynamic member leaves the group first. Once unsubscribed, only the queued callbacks and the revocation of the partitions they
    // assign remain, except during a rebalance: librdkafka then defers the unsubscribe until the rebalance completes, and an assignment
    // arriving between the last poll and Close is still run by Close, unless the LeaveGroup request is awaited.
    // With the classic protocol and the cooperative sticky partition assignment strategy, librdkafka sends the LeaveGroup request once
    // the revocation completes, including the commit of the revoked offsets (e.g. by the auto-commit), but skips it if Close comes first,
    // leaving the partitions unassigned until the session times out. It clears the member id when it leaves, so that's awaited as well,
    // which also makes a disconnect during a rebalance wait for the rebalance to complete. With the range and round robin strategies the
    // group is left on Close anyway, and with the consumer protocol (KIP-848) the group is left anyway (temporarily by a static member),
    // while the member id is generated by the client and kept for the lifetime of the consumer.
    // A static member (group.instance.id) of a classic group doesn't unsubscribe instead, since librdkafka would send the LeaveGroup
    // request: only Close keeps its membership (KIP-345), so that it gets its partitions back if it rejoins within the session timeout.
    // Its assignment isn't released before Close, which follows the first empty poll right away, without further native calls widening
    // the window in which an assignment arriving after the poll is still run by Close.
    // If the callbacks or the leaving of the group don't complete within the timeout (e.g. a cooperative rebalance waiting for another
    // member), Close revokes the assignment itself, discarding the assignments arriving afterwards.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged, the consumer is closed anyway")]
    [SuppressMessage("Critical Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Sequential close preparation of the consumer, where splitting would obscure the ordering of the native calls")]
    private void PrepareClose(IConsumer<byte[]?, byte[]?> confluentConsumer)
    {
        bool isClassicStaticMember = Configuration.GroupProtocol != GroupProtocol.Consumer &&
                                     !string.IsNullOrEmpty(Configuration.GroupInstanceId);

        PauseAssignment(confluentConsumer);

        if (!isClassicStaticMember)
        {
            try
            {
                confluentConsumer.Unsubscribe();
            }
            catch (Exception ex)
            {
                _logger.LogConsumerLeaveGroupError(Consumer, ex);
                return;
            }
        }

        bool awaitLeaveGroupRequest = !isClassicStaticMember &&
                                      Configuration.GroupProtocol != GroupProtocol.Consumer &&
                                      Configuration.PartitionAssignmentStrategy == PartitionAssignmentStrategy.CooperativeSticky;
        Stopwatch stopwatch = Stopwatch.StartNew();
        TimeSpan pollTimeout = TimeSpan.Zero;

        while (stopwatch.Elapsed < LeaveGroupTimeout)
        {
            try
            {
                // A poll returns early only with a record, which is discarded without being stored and will be consumed again. An
                // empty poll ran every callback queued until its timeout.
                if (confluentConsumer.Consume(pollTimeout) != null)
                {
                    // The partitions assigned by a callback run by the poll aren't paused yet
                    if (isClassicStaticMember)
                        PauseAssignment(confluentConsumer);
                }
                else if (isClassicStaticMember)
                {
                    return;
                }
                else if (confluentConsumer.Assignment.Count == 0 &&
                         (!awaitLeaveGroupRequest || string.IsNullOrEmpty(confluentConsumer.MemberId)))
                {
                    return;
                }
            }
            catch (KafkaException ex) when (ex.Error.IsFatal)
            {
                _logger.LogConsumerLeaveGroupError(Consumer, ex);
                return;
            }
            catch (Exception ex)
            {
                // A failed callback or record doesn't prevent the next ones from running
                _logger.LogConsumerLeaveGroupError(Consumer, ex);
            }

            // A poll waits for its whole timeout after running the callbacks
            pollTimeout = Configuration.PollingTimeout < LeaveGroupPollTimeout ? Configuration.PollingTimeout : LeaveGroupPollTimeout;
        }

        _logger.LogConsumerLeaveGroupTimeout(LeaveGroupTimeout, Consumer);
    }

    // The pause discards the prefetched records, which would otherwise be polled one by one
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged, the consumer is closed anyway")]
    private void PauseAssignment(IConsumer<byte[]?, byte[]?> confluentConsumer)
    {
        try
        {
            confluentConsumer.Pause(confluentConsumer.Assignment);
        }
        catch (Exception ex)
        {
            _logger.LogConsumerLeaveGroupError(Consumer, ex);
        }
    }

    private async ValueTask PerformStaticAssignmentAsync()
    {
        List<TopicPartitionOffset> assignment = [];

        try
        {
            foreach (KafkaConsumerEndpointConfiguration endpointConfiguration in Configuration.Endpoints)
            {
                await foreach (TopicPartitionOffset topicPartitionOffset in GetAssignmentAsync(endpointConfiguration).ConfigureAwait(false))
                {
                    assignment.Add(topicPartitionOffset);
                }
            }
        }
        finally
        {
            _adminClient?.Dispose();
            _adminClient = null;
        }

        _confluentConsumer!.Assign(assignment);

        // A static assignment raises no rebalance callback
        Consumer.ResetAssignment(assignment);

        assignment.ForEach(topicPartitionOffset => _logger.LogPartitionStaticallyAssigned(topicPartitionOffset, Consumer));
    }

    private async IAsyncEnumerable<TopicPartitionOffset> GetAssignmentAsync(KafkaConsumerEndpointConfiguration endpointConfiguration)
    {
        StoredOffsetsLoader storedOffsetsLoader = new(_offsetStoreFactory, Configuration, _serviceProvider);

        foreach (TopicPartitionOffset topicPartitionOffset in endpointConfiguration.TopicPartitions)
        {
            if (topicPartitionOffset.Partition == Partition.Any && endpointConfiguration.PartitionOffsetsProvider != null)
            {
                IEnumerable<TopicPartitionOffset> providedTopicPartitionOffsets =
                    await GetAssignmentViaProviderAsync(endpointConfiguration.PartitionOffsetsProvider, topicPartitionOffset).ConfigureAwait(false);

                foreach (TopicPartitionOffset providedTopicPartitionOffset in providedTopicPartitionOffsets)
                {
                    yield return storedOffsetsLoader.ApplyStoredOffset(providedTopicPartitionOffset);
                }
            }
            else
            {
                yield return storedOffsetsLoader.ApplyStoredOffset(topicPartitionOffset);
            }
        }
    }

    private async ValueTask<IEnumerable<TopicPartitionOffset>> GetAssignmentViaProviderAsync(
        Func<IReadOnlyCollection<TopicPartition>, ValueTask<IEnumerable<TopicPartitionOffset>>> partitionOffsetsProvider,
        TopicPartitionOffset topicPartitionOffset)
    {
        _adminClient ??= _adminClientFactory.GetClient(Configuration.ToConfluentAdminClientConfig());

        List<TopicPartition> availablePartitions =
        [
            .. _adminClient
                .GetMetadata(topicPartitionOffset.Topic, Configuration.GetMetadataTimeout)
                .Topics[0].Partitions
                .Select(metadata => new TopicPartition(topicPartitionOffset.Topic, metadata.PartitionId))
        ];

        return await partitionOffsetsProvider.Invoke(availablePartitions).ConfigureAwait(false);
    }

    private CommittedOffsets CommitCore(Func<IConsumer<byte[]?, byte[]?>, IEnumerable<TopicPartitionOffset>> commitFunction)
    {
        if (Status is not ClientStatus.Initialized and not ClientStatus.Disconnecting)
            throw new InvalidOperationException(NotConnectedMessage);

        try
        {
            IEnumerable<TopicPartitionOffset> offsets = InvokeBlocking(confluentConsumer =>
                Configuration.CommitOffsets ? commitFunction.Invoke(confluentConsumer) : []);

            return new CommittedOffsets(
                [.. offsets.Select(offset => new TopicPartitionOffsetError(offset, new Error(ErrorCode.NoError)))],
                new Error(ErrorCode.NoError));
        }
        catch (TopicPartitionOffsetException ex)
        {
            return new CommittedOffsets(ex.Results, ex.Error);
        }
        catch (KafkaException ex)
        {
            return new CommittedOffsets(null, ex.Error);
        }
    }

    // The call waits for the broker without holding the lock, which would delay every other native call. The disconnect waits for it, since
    // the native consumer can't be released in the meantime.
    private T InvokeBlocking<T>(Func<IConsumer<byte[]?, byte[]?>, T> function)
    {
        IConsumer<byte[]?, byte[]?> confluentConsumer;

        lock (_confluentConsumerLock)
        {
            confluentConsumer = GetConfluentConsumer();
            _blockingCallsCount++;
        }

        try
        {
            return function.Invoke(confluentConsumer);
        }
        finally
        {
            lock (_confluentConsumerLock)
            {
                if (--_blockingCallsCount == 0)
                    _blockingCallsCompletion?.TrySetResult();
            }
        }
    }

    // Must be called while holding the lock, in the same section that prevents further calls
    private Task GetBlockingCallsCompletionAsync()
    {
        if (_blockingCallsCount == 0)
            return Task.CompletedTask;

        _blockingCallsCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        return _blockingCallsCompletion.Task;
    }

    // Must be called while holding the lock. While disconnecting, only the disconnecting thread can use the native consumer.
    private IConsumer<byte[]?, byte[]?>? GetConfluentConsumerOrDefault() =>
        _disconnectingThreadId == 0 || _disconnectingThreadId == Environment.CurrentManagedThreadId ? _confluentConsumer : null;

    private IConsumer<byte[]?, byte[]?> GetConfluentConsumer() =>
        GetConfluentConsumerOrDefault() ?? throw new InvalidOperationException("The underlying consumer is not initialized.");

    private void Subscribe() =>
        _confluentConsumer!.Subscribe(
            Configuration.Endpoints
                .SelectMany(endpoint => endpoint.TopicPartitions)
                .Select(topicPartitionOffset => topicPartitionOffset.Topic)
                .Distinct());
}
