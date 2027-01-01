// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka.Mocks;

// The simulated delays and polls elapse in real time instead of following the injected TimeProvider, since the consumers couldn't
// otherwise be assigned any partition, consume or commit in a test whose fake clock is frozen
internal sealed class MockedConfluentConsumer : IMockedConfluentConsumer
{
    // Like in librdkafka, -2000 is the end of the partition and -2005 the fifth last offset
    private const long EndRelativeOffsetsBase = -2000;

    private readonly IInMemoryTopicCollection _topics;

    private readonly IInternalMockedConsumerGroup _consumerGroup;

    private readonly IMockedKafkaOptions _options;

    // Guards the assignment state, including the current and EOF offsets. Taken before the offsets lock when nested.
    private readonly System.Threading.Lock _assignmentStateLock = new();

    // Taken before the other locks
    private readonly System.Threading.Lock _autoCommitLock = new();

    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _currentOffsets = [];

    // The offsets following the last returned records. Like in librdkafka, a seek unsets them.
    private readonly Dictionary<TopicPartition, Offset> _positions = [];

    // Guards the stored, the committable and the known committed offsets
    private readonly System.Threading.Lock _offsetsLock = new();

    // The processing progress: the offsets passed to StoreOffset or Seek
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _storedOffsets = [];

    // The offsets passed to StoreOffset. Like in librdkafka, they are kept after a commit.
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _committableOffsets = [];

    // The committed offset the partition started from, or the last one committed by this consumer. Like in librdkafka, neither a seek nor
    // a revocation resets it.
    private readonly Dictionary<TopicPartition, Offset> _knownCommittedOffsets = [];

    private readonly Dictionary<TopicPartition, Offset> _lastEofOffsets = [];

    private readonly int _autoCommitIntervalMs;

    private readonly System.Threading.Lock _pausedPartitionsLock = new();

    private readonly HashSet<TopicPartition> _pausedPartitions = [];

    private readonly HashSet<TopicPartition> _pendingRevocations = [];

    // The partitions passed to the assigned handler and neither revoked nor manually unassigned or replaced since, including the ones that
    // couldn't be assigned afterward
    private readonly HashSet<TopicPartition> _notifiedPartitions = [];

    // The partitions manually assigned and neither revoked nor manually unassigned or replaced since, which have to be kept when a
    // revocation that was queued before completes
    private readonly HashSet<TopicPartition> _manuallyAssignedPartitions = [];

    // The starting offsets that depend on the committed offsets, which have to be read again when the rebalance completes
    private readonly List<TopicPartitionOffset> _provisionalOffsets = [];

    private readonly List<TopicPartition> _assignment = [];

    private IReadOnlyCollection<TopicPartition> _revokingPartitions = [];

    // The failure of a revocation started by the group, not thrown by the poll yet
    private Exception? _rebalanceException;

    private long _rebalanceGeneration;

    private bool _partitionsAssigned;

    private bool _assignmentInProgress;

    // Set when the consumer is unsubscribed, closed or manually assigned or unassigned, so that a running assignment pass is discarded
    private bool _assignmentSuperseded;

    private bool _revocationInProgress;

    // Set until the whole assignment is released, since the poll reports the loss later
    private bool _isAssignmentLost;

    private IReadOnlyList<string> _subscription = [];

    public MockedConfluentConsumer(
        ConsumerConfig config,
        IInMemoryTopicCollection topics,
        IMockedConsumerGroupsCollection consumerGroups,
        IMockedKafkaOptions options)
        : this(
            config,
            topics,
            GetConsumerGroup(config, consumerGroups),
            options)
    {
    }

    internal MockedConfluentConsumer(
        ConsumerConfig config,
        IInMemoryTopicCollection topics,
        IInternalMockedConsumerGroup consumerGroup,
        IMockedKafkaOptions options)
    {
        _topics = Check.NotNull(topics);
        _options = Check.NotNull(options);
        _consumerGroup = Check.NotNull(consumerGroup);

        Name = $"{config.ClientId ?? "mocked"}.{Guid.NewGuid():N}";
        Config = Check.NotNull(config);

        if (config.GroupProtocol == GroupProtocol.Consumer)
            MemberId = Guid.NewGuid().ToString("N");

        ConsumerGroupMetadata = new MockedConsumerGroupMetadata(_consumerGroup);

        if (config.EnableAutoCommit ?? true)
        {
            _autoCommitIntervalMs = options.OverriddenAutoCommitIntervalMs ??
                                    config.AutoCommitIntervalMs ??
                                    5000;

            Task.Run(AutoCommitAsync).FireAndForget();
        }
    }

    public Handle Handle => throw new NotSupportedException();

    public string Name { get; }

    // Like librdkafka, the member id is set while the consumer is a member of a classic group, while with the consumer protocol
    // (KIP-848) it's generated by the client and kept for the lifetime of the consumer
    public string MemberId { get; private set; } = "";

    public ConsumerConfig Config { get; }

    // A copy, like the one returned by Confluent.Kafka, that the concurrent revocations can't modify
    [SuppressMessage("Critical Code Smell", "S2365:Properties should not make collection or array copies", Justification = "The property and its mutable List type are defined by IConsumer")]
    public List<TopicPartition> Assignment
    {
        get
        {
            lock (_assignmentStateLock)
            {
                return [.. _assignment];
            }
        }
    }

    // A copy, like the one returned by Confluent.Kafka: the subscription is replaced, never modified, since the rebalance reads it
    // concurrently
    [SuppressMessage("Critical Code Smell", "S2365:Properties should not make collection or array copies", Justification = "The property and its mutable List type are defined by IConsumer")]
    public List<string> Subscription => [.. _subscription];

    public IConsumerGroupMetadata ConsumerGroupMetadata { get; }

    public bool PartitionsAssigned
    {
        get
        {
            lock (_assignmentStateLock)
            {
                return _partitionsAssigned;
            }
        }
    }

    public bool IsDisposed { get; private set; }

    internal Action<IConsumer<byte[]?, byte[]?>, string>? StatisticsHandler { get; set; }

    internal Action<IConsumer<byte[]?, byte[]?>, Error>? ErrorHandler { get; set; }

    internal Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>? PartitionsAssignedHandler { get; set; }

    internal Func<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>, IEnumerable<TopicPartitionOffset>>? PartitionsRevokedHandler { get; set; }

    // Like in Confluent.Kafka, the lost partitions are passed to the revoked handler if this one isn't set
    internal Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>>? PartitionsLostHandler { get; set; }

    internal Action<IConsumer<byte[]?, byte[]?>, CommittedOffsets>? OffsetsCommittedHandler { get; set; }

    public int AddBrokers(string brokers) => throw new NotSupportedException();

    public ConsumeResult<byte[]?, byte[]?>? Consume(int millisecondsTimeout) => Consume(TimeSpan.FromMilliseconds(millisecondsTimeout));

    public ConsumeResult<byte[]?, byte[]?> Consume(CancellationToken cancellationToken = default)
    {
        ConsumeResult<byte[]?, byte[]?>? result;

        while (!TryConsume(cancellationToken, out result) || result == null)
        {
            Thread.Sleep(10);
        }

        return result;
    }

    public ConsumeResult<byte[]?, byte[]?>? Consume(TimeSpan timeout)
    {
        DateTime startTime = DateTime.UtcNow;
        while (DateTime.UtcNow - startTime < timeout)
        {
            // A cancellation token is still needed to avoid blocking too long for cases when the partition assignment is delayed
            // by a lot (health check tests, for example)
            using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromMilliseconds(100));

            try
            {
                if (TryConsume(cancellationTokenSource.Token, out ConsumeResult<byte[]?, byte[]?>? result))
                {
                    // Only return a result if it is not null, otherwise continue trying to consume
                    if (result != null)
                        return result;
                }
                else
                {
                    // Break early if the partitions are not assigned yet (e.g., during rebalancing)
                    return null;
                }
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancellationTokenSource.Token)
            {
                // Swallow the exception since the caller doesn't expect it from this method, unless it was thrown by a handler
                return null;
            }

            Thread.Sleep(10);
        }

        return null;
    }

    [SuppressMessage("Minor Code Smell", "S3236:Caller information arguments should not be provided explicitly", Justification = "The materialized copy is validated but reported as the topics parameter")]
    public void Subscribe(IEnumerable<string> topics)
    {
        Check.ThrowObjectDisposedIf(IsDisposed, GetType());
        CheckGroupIdNotEmpty();

        IReadOnlyList<string> topicsList = Check.NotNull(topics).AsReadOnlyList();
        Check.NotEmpty(topicsList, nameof(topics));
        Check.HasNoEmpties(topicsList, nameof(topics));
        topicsList.Where(KafkaTopicPattern.IsPattern).ForEach(ThrowIfInvalidPattern);

        _subscription = [.. topicsList];
        _consumerGroup.Subscribe(this, topicsList);

        SetMemberIdIfSubscribed();
    }

    public void Subscribe(string topic) => Subscribe([topic]);

    public void Unsubscribe()
    {
        Check.ThrowObjectDisposedIf(IsDisposed, GetType());
        CheckGroupIdNotEmpty();

        bool subscribed = _subscription.Count > 0;

        if (subscribed)
            AutoCommitReleasedPartitions(Assignment);

        _consumerGroup.Unsubscribe(this);
        _subscription = [];

        try
        {
            RevokeAssignmentOnLeave(subscribed);
        }
        finally
        {
            // Like librdkafka, which clears the member id when it leaves the group after the revocation
            ClearClassicMemberId();
        }
    }

    public void Assign(TopicPartition partition) =>
        Assign([new TopicPartitionOffset(partition, Offset.Unset)]);

    public void Assign(TopicPartitionOffset partition) => Assign([partition]);

    public void Assign(IEnumerable<TopicPartitionOffset> partitions)
    {
        IReadOnlyList<TopicPartitionOffset> partitionsList = Check.NotNull(partitions).AsReadOnlyList();
        long assignmentGeneration;

        lock (_assignmentStateLock)
        {
            ResetAssignment();
            assignmentGeneration = _rebalanceGeneration;

            foreach (TopicPartitionOffset topicPartitionOffset in partitionsList)
            {
                _assignment.Add(topicPartitionOffset.TopicPartition);
                Seek(GetStartingOffset(topicPartitionOffset));
            }

            _manuallyAssignedPartitions.UnionWith(_assignment);
        }

        _consumerGroup.Assign(this, partitionsList.Select(partition => partition.TopicPartition));

        lock (_assignmentStateLock)
        {
            if (assignmentGeneration == _rebalanceGeneration &&
                _assignment.ToHashSet().SetEquals(_consumerGroup.GetAssignment(this)))
            {
                _partitionsAssigned = true;
            }
        }
    }

    public void Assign(IEnumerable<TopicPartition> partitions) =>
        Assign(partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset)));

    public void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions) =>
        throw new NotSupportedException();

    public void IncrementalAssign(IEnumerable<TopicPartition> partitions) =>
        throw new NotSupportedException();

    public void IncrementalUnassign(IEnumerable<TopicPartition> partitions) =>
        throw new NotSupportedException();

    public void Unassign()
    {
        lock (_assignmentStateLock)
        {
            ResetAssignment();
        }

        _consumerGroup.Unassign(this);
    }

    public void StoreOffset(ConsumeResult<byte[]?, byte[]?> result)
    {
        Check.NotNull(result);

        Check.ThrowObjectDisposedIf(IsDisposed, GetType());

        // Like Confluent.Kafka, store the offset of the next record to consume
        StoreOffset(new TopicPartitionOffset(result.TopicPartition, result.Offset + 1, result.LeaderEpoch));
    }

    public void StoreOffset(TopicPartitionOffset offset)
    {
        Check.ThrowObjectDisposedIf(IsDisposed, GetType());

        Check.NotNull(offset);

        lock (_offsetsLock)
        {
            _storedOffsets[offset.TopicPartition] = offset;
            _committableOffsets[offset.TopicPartition] = offset;
        }
    }

    // Like librdkafka, skip the partitions whose stored offset isn't greater than the committed one, as far as this consumer knows
    public List<TopicPartitionOffset> Commit()
    {
        Check.ThrowObjectDisposedIf(IsDisposed, GetType());
        CheckGroupIdNotEmpty();

        lock (_assignmentStateLock)
        {
            lock (_offsetsLock)
            {
                List<TopicPartitionOffset> offsets =
                [
                    .. _committableOffsets.Values.Where(offset =>
                        !_knownCommittedOffsets.TryGetValue(offset.TopicPartition, out Offset committedOffset) ||
                        offset.Offset > committedOffset)
                ];

                if (offsets.Count == 0)
                    return [];

                if (_isAssignmentLost)
                    throw new KafkaException(ErrorCode.Local_AssignmentLost);

                CommitCore(offsets);

                return offsets;
            }
        }
    }

    // Like librdkafka, commit the specified offsets as they are, also if lower than the committed ones. Only the broker can refuse them.
    public void Commit(IEnumerable<TopicPartitionOffset> offsets)
    {
        IReadOnlyCollection<TopicPartitionOffset> offsetsCollection = Check.NotNull(offsets).AsReadOnlyCollection();

        Check.ThrowObjectDisposedIf(IsDisposed, GetType());
        CheckGroupIdNotEmpty();

        lock (_assignmentStateLock)
        {
            if (_isAssignmentLost)
                throw new KafkaException(ErrorCode.UnknownMemberId);

            lock (_offsetsLock)
            {
                CommitCore(offsetsCollection);
            }
        }
    }

    public void Commit(ConsumeResult<byte[]?, byte[]?> result) => throw new NotSupportedException();

    public void Seek(TopicPartitionOffset tpo)
    {
        Check.NotNull(tpo);

        TopicPartitionOffset offset = GetStartingOffset(tpo);

        // Called by the rebalance callbacks and the rollbacks as well, concurrently with the consume
        lock (_assignmentStateLock)
        {
            _currentOffsets[offset.TopicPartition] = offset;
            _positions.Remove(offset.TopicPartition);

            // Like librdkafka, which reports the end of the partition again after a seek
            _lastEofOffsets.Remove(offset.TopicPartition);

            lock (_offsetsLock)
            {
                // Reset processing progress without making the seek offset eligible for commit
                _storedOffsets[offset.TopicPartition] = offset;
            }
        }
    }

    public void Pause(IEnumerable<TopicPartition> partitions)
    {
        lock (_pausedPartitionsLock)
        {
            _pausedPartitions.UnionWith(partitions);
        }
    }

    public void Resume(IEnumerable<TopicPartition> partitions)
    {
        TopicPartition[] resumedPartitions;

        lock (_pausedPartitionsLock)
        {
            resumedPartitions = [.. partitions.Where(_pausedPartitions.Remove)];
        }

        // Like librdkafka, which reports the end of the partition again when it's resumed, but only if it was paused
        lock (_assignmentStateLock)
        {
            foreach (TopicPartition partition in resumedPartitions)
            {
                _lastEofOffsets.Remove(partition);
            }
        }
    }

    public List<TopicPartitionOffset> Committed(TimeSpan timeout) => throw new NotSupportedException();

    public List<TopicPartitionOffset> Committed(
        IEnumerable<TopicPartition> partitions,
        TimeSpan timeout) =>
        throw new NotSupportedException();

    public Offset Position(TopicPartition partition)
    {
        lock (_assignmentStateLock)
        {
            return _positions.GetValueOrDefault(partition, Offset.Unset);
        }
    }

    public List<TopicPartitionOffset> OffsetsForTimes(IEnumerable<TopicPartitionTimestamp> timestampsToSearch, TimeSpan timeout) =>
        [
            .. timestampsToSearch.Select(partitionTimestamp => new TopicPartitionOffset(
                partitionTimestamp.TopicPartition,
                GetOffsetForTimestamp(partitionTimestamp)))
        ];

    public WatermarkOffsets GetWatermarkOffsets(TopicPartition topicPartition) =>
        throw new NotSupportedException();

    public WatermarkOffsets QueryWatermarkOffsets(TopicPartition topicPartition, TimeSpan timeout) =>
        throw new NotSupportedException();

    public TopicPartitionOffset GetStoredOffset(TopicPartition topicPartition)
    {
        lock (_offsetsLock)
        {
            return _storedOffsets.TryGetValue(topicPartition, out TopicPartitionOffset? topicPartitionOffset)
                ? topicPartitionOffset
                : new TopicPartitionOffset(topicPartition, Offset.Unset);
        }
    }

    public void Close()
    {
        bool subscribed = _subscription.Count > 0;

        // Like librdkafka, commit a manual assignment too
        AutoCommitReleasedPartitions(Assignment);

        _consumerGroup.Remove(this);
        _subscription = [];

        // Like librdkafka, revoke the assignment of a consumer closed while still subscribed (e.g. a static member, which doesn't
        // unsubscribe in order to keep its membership). A manual assignment isn't revoked.
        try
        {
            RevokeAssignmentOnLeave(subscribed);
        }
        finally
        {
            ClearClassicMemberId();
        }
    }

    public void SetSaslCredentials(string username, string password) => throw new NotSupportedException();

    // Like Confluent.Kafka disposing a consumer that wasn't closed, leave the group without running the rebalance callbacks
    public void Dispose()
    {
        _consumerGroup.Remove(this);
        _subscription = [];
        ClearClassicMemberId();
        IsDisposed = true;
    }

    internal bool TryGetAssignment(out IReadOnlyCollection<TopicPartition> assignment)
    {
        lock (_assignmentStateLock)
        {
            assignment = _partitionsAssigned ? [.. _assignment] : [];

            return _partitionsAssigned;
        }
    }

    internal void OnRebalancing()
    {
        lock (_assignmentStateLock)
        {
            _rebalanceGeneration++;
            _partitionsAssigned = false;
        }
    }

    internal void OnPartitionsRevoked(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        IReadOnlyCollection<TopicPartition>? partitionsToRevoke;

        lock (_assignmentStateLock)
        {
            // The assignment handler updates the outer KafkaConsumer before it returns. Defer revocation while that
            // handler is running to preserve the assigned-then-revoked callback order and final Connected status.
            QueueRevocation(topicPartitions);

            if (!TryStartRevocation(out partitionsToRevoke))
                return;
        }

        // The group invokes this method from its own thread and ignores the failure: like Confluent.Kafka, the poll throws it
        ProcessRevocations(partitionsToRevoke, throwFromPoll: true);
    }

    /// <summary>
    ///     Marks the whole assignment as lost, like when the broker doesn't know the member anymore. Nothing can be committed from now on,
    ///     until the next poll invokes the lost handler and releases the partitions.
    /// </summary>
    internal void OnAssignmentLost()
    {
        lock (_assignmentStateLock)
        {
            _isAssignmentLost = true;
            ClearClassicMemberId();
            _rebalanceGeneration++;
            _partitionsAssigned = false;
        }
    }

    internal bool EnsurePartitionsAssigned(CancellationToken cancellationToken)
    {
        ReleaseLostAssignment();

        long assignmentGeneration;

        lock (_assignmentStateLock)
        {
            // Checked together with the state that allows a new assignment, or the partitions could be assigned again, and their records
            // consumed twice, before the failure is thrown
            if (_rebalanceException != null)
            {
                Exception rebalanceException = _rebalanceException;
                _rebalanceException = null;
                throw rebalanceException;
            }

            if (_partitionsAssigned)
                return true;

            if (_assignmentInProgress || _revocationInProgress ||
                _consumerGroup.IsRebalancing || _consumerGroup.IsRebalanceScheduled)
            {
                return false;
            }

            _assignmentInProgress = true;
            _assignmentSuperseded = false;
            assignmentGeneration = _rebalanceGeneration;
        }

        bool assignmentPassCompleted = false;

        try
        {
            if (_options.PartitionsAssignmentDelay > TimeSpan.Zero)
                Task.Delay(_options.PartitionsAssignmentDelay, cancellationToken).SafeWait();

            List<TopicPartition> currentAssignment = Assignment;
            IReadOnlyCollection<TopicPartition> assignedPartitions =
            [
                .. _consumerGroup
                    .GetAssignment(this)
                    .Where(topicPartition => !currentAssignment.Contains(topicPartition))
            ];

            lock (_assignmentStateLock)
            {
                // A rebalance changes the generation before changing the group assignment. If one started meanwhile, the partitions might
                // still be processed by their previous owner, whose last commit determines the starting offset. A consumer leaving the
                // group isn't included in the following rebalances, so its generation doesn't change.
                if (assignmentGeneration != _rebalanceGeneration || _assignmentSuperseded)
                    return false;

                _notifiedPartitions.UnionWith(assignedPartitions);
            }

            // Never hold the assignment-state lock across callbacks. A concurrent or reentrant revocation is queued
            // until this handler returns, and processed after the returned partitions are assigned or discarded.
            List<TopicPartitionOffset> partitionOffsets = InvokePartitionsAssignedHandler(assignedPartitions);

            bool assignmentCompleted = CompleteAssignment(assignmentGeneration, partitionOffsets);
            assignmentPassCompleted = true;
            return assignmentCompleted;
        }
        finally
        {
            if (!assignmentPassCompleted)
                AbortAssignment();
        }
    }

    [SuppressMessage("Style", "SA1204:Static members should appear before non-static members", Justification = "Used by the delegating constructor.")]
    private static IInternalMockedConsumerGroup GetConsumerGroup(
        ConsumerConfig config,
        IMockedConsumerGroupsCollection consumerGroups)
    {
        Check.NotNull(config);
        Check.NotNull(consumerGroups);

        IMockedConsumerGroup consumerGroup = !string.IsNullOrEmpty(config.GroupId)
            ? consumerGroups.Get(config)
            : consumerGroups.Get(Guid.NewGuid().ToString(), config.BootstrapServers);

        return (IInternalMockedConsumerGroup)consumerGroup;
    }

    // Like the real client with the default read_committed isolation, the end is the last stable offset: the first record of a pending
    // transaction or, if none is pending, the next record to be produced
    private static Offset GetEndOffset(IInMemoryTopic topic, Partition partition) =>
        ((InMemoryPartition)topic.Partitions[partition]).GetLastStableOffset();

    // Like librdkafka, which rejects the subscription with an invalid regular expression
    private static void ThrowIfInvalidPattern(string pattern)
    {
        try
        {
            _ = KafkaTopicPattern.Create(pattern);
        }
        catch (ArgumentException ex)
        {
            throw new KafkaException(new Error(ErrorCode.Local_InvalidArg, $"Invalid regular expression '{pattern}': {ex.Message}"));
        }
    }

    private List<TopicPartitionOffset> InvokePartitionsAssignedHandler(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        try
        {
            return PartitionsAssignedHandler?.Invoke(this, topicPartitions.AsList()).ToList() ??
                   [.. topicPartitions.Select(topicPartition => new TopicPartitionOffset(topicPartition, Offset.Unset))];
        }
        catch
        {
            // Like Confluent.Kafka, which drops the whole assignment if the handler fails. Unlike there, the next poll assigns the
            // partitions again.
            ReleasePartitions(Assignment);
            throw;
        }
    }

    private void RevokePartitions(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        bool handlerFailed = true;
        bool isAssignmentLost = IsAssignmentLost();

        try
        {
            List<TopicPartitionOffset> revokedOffsets;

            lock (_assignmentStateLock)
            {
                revokedOffsets =
                [
                    .. topicPartitions.Select(topicPartition => _currentOffsets.GetValueOrDefault(
                        topicPartition,
                        new TopicPartitionOffset(topicPartition, Offset.Unset)))
                ];
            }

            if (isAssignmentLost && PartitionsLostHandler != null)
                PartitionsLostHandler.Invoke(this, revokedOffsets);
            else
                PartitionsRevokedHandler?.Invoke(this, revokedOffsets);

            handlerFailed = false;
        }
        finally
        {
            // Like Confluent.Kafka, which drops the whole assignment if the handler fails, also when revoking only some partitions
            ReleasePartitions(handlerFailed ? [.. topicPartitions.Union(Assignment)] : topicPartitions);
        }
    }

    private void ReleasePartitions(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        try
        {
            // Like librdkafka, which commits the released partitions even if the handler fails
            AutoCommitReleasedPartitions(topicPartitions);
        }
        finally
        {
            lock (_assignmentStateLock)
            {
                foreach (TopicPartition topicPartition in topicPartitions)
                {
                    bool keepAssignment = _manuallyAssignedPartitions.Contains(topicPartition);

                    lock (_offsetsLock)
                    {
                        _committableOffsets.Remove(topicPartition);

                        if (!keepAssignment)
                            _storedOffsets.Remove(topicPartition);
                    }

                    _lastEofOffsets.Remove(topicPartition);

                    if (keepAssignment)
                        continue;

                    _assignment.Remove(topicPartition);
                    _currentOffsets.Remove(topicPartition);
                    _positions.Remove(topicPartition);
                }

                if (_assignment.Count == 0)
                {
                    _isAssignmentLost = false;
                    SetMemberIdIfSubscribed();
                }
            }
        }
    }

    // Like librdkafka, commit also an offset lower than the committed one. The consumer might have been disposed while a handler was running.
    // A consumer leaving the group must call it before, because the partitions can be assigned to another consumer while its revoked handler
    // is still running: once committed, the offsets aren't committed again, or they could replace the ones of the new owner.
    private void AutoCommitReleasedPartitions(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        if (IsDisposed || Config.EnableAutoCommit == false || string.IsNullOrEmpty(Config.GroupId))
            return;

        AutoCommit(() =>
        {
            lock (_assignmentStateLock)
            {
                if (_isAssignmentLost)
                    return [];

                lock (_offsetsLock)
                {
                    List<TopicPartitionOffset> offsets =
                        [.. _committableOffsets.Values.Where(offset => topicPartitions.Contains(offset.TopicPartition))];

                    CommitCore(offsets);

                    foreach (TopicPartitionOffset offset in offsets)
                    {
                        _committableOffsets.Remove(offset.TopicPartition);
                    }

                    return offsets;
                }
            }
        });
    }

    private bool IsAssignmentLost()
    {
        lock (_assignmentStateLock)
        {
            return _isAssignmentLost;
        }
    }

    // Like Confluent.Kafka, report the loss of the whole assignment when polling, before the consumer joins the group again
    private void ReleaseLostAssignment()
    {
        IReadOnlyCollection<TopicPartition>? partitionsToRevoke;

        lock (_assignmentStateLock)
        {
            if (!_isAssignmentLost)
                return;

            QueueRevocation([.. _assignment.Union(_notifiedPartitions)]);

            if (!TryStartRevocation(out partitionsToRevoke))
            {
                // The revocation in progress, if any, releases the partitions
                _isAssignmentLost = _assignment.Count > 0;

                if (!_isAssignmentLost)
                    SetMemberIdIfSubscribed();

                return;
            }
        }

        ProcessRevocations(partitionsToRevoke);
    }

    private bool TryConsume(CancellationToken cancellationToken, out ConsumeResult<byte[]?, byte[]?>? result)
    {
        Check.ThrowObjectDisposedIf(IsDisposed, GetType());

        cancellationToken.ThrowIfCancellationRequested();

        if (!EnsurePartitionsAssigned(cancellationToken))
        {
            result = null;
            return false;
        }

        List<TopicPartitionOffset> currentOffsets;

        lock (_assignmentStateLock)
        {
            currentOffsets = [.. _currentOffsets.Values];
        }

        // Process the assigned partitions starting from the one that consumed fewer messages
        IOrderedEnumerable<TopicPartitionOffset> topicPartitionsOffsets =
            currentOffsets
                .Where(topicPartitionOffset => !IsPaused(
                    topicPartitionOffset.Topic,
                    topicPartitionOffset.Partition))
                .OrderBy(topicPartitionOffset => (int)(long)topicPartitionOffset.Offset);

        cancellationToken.ThrowIfCancellationRequested();

        foreach (TopicPartitionOffset topicPartitionOffset in topicPartitionsOffsets)
        {
            IInMemoryTopic topic = _topics.Get(topicPartitionOffset.Topic, Config);

            // Read first, not to include the messages produced after trying to pull one
            Offset? endOffset = Config.EnablePartitionEof == true ? GetEndOffset(topic, topicPartitionOffset.Partition) : null;

            bool pulled = topic.Partitions[topicPartitionOffset.Partition].TryPull(topicPartitionOffset.Offset, out result);

            cancellationToken.ThrowIfCancellationRequested();

            lock (_assignmentStateLock)
            {
                // Like librdkafka discarding the fetched messages, skip the partition revoked, paused or sought (e.g. rolled back) meanwhile
                if (!IsCurrentOffset(topicPartitionOffset) || IsPaused(topicPartitionOffset.Topic, topicPartitionOffset.Partition))
                    continue;

                if (pulled)
                {
                    _currentOffsets[result!.TopicPartition] = new TopicPartitionOffset(result.TopicPartition, result.Offset + 1);
                    _positions[result.TopicPartition] = result.Offset + 1;
                    return true;
                }

                if (endOffset != null && GetEofMessageIfNeeded(topicPartitionOffset, endOffset.Value, out result))
                    return true;
            }
        }

        result = null;
        return true;
    }

    // Must be called holding the assignment state lock
    private bool IsCurrentOffset(TopicPartitionOffset topicPartitionOffset) =>
        _assignment.Contains(topicPartitionOffset.TopicPartition) &&
        _currentOffsets.TryGetValue(topicPartitionOffset.TopicPartition, out TopicPartitionOffset? currentOffset) &&
        currentOffset.Offset == topicPartitionOffset.Offset;

    private bool CompleteAssignment(
        long assignmentGeneration,
        IReadOnlyCollection<TopicPartitionOffset> partitionOffsets)
    {
        bool assignmentCompleted;
        IReadOnlyCollection<TopicPartition>? partitionsToRevoke;

        lock (_assignmentStateLock)
        {
            IReadOnlyCollection<TopicPartition> groupAssignment = _consumerGroup.GetAssignment(this);
            HashSet<TopicPartition> resultingAssignment =
            [
                .. _assignment,
                .. partitionOffsets.Select(partitionOffset => partitionOffset.TopicPartition)
            ];

            bool assignmentMatches = !_assignmentSuperseded && resultingAssignment.SetEquals(groupAssignment);

            // Like Confluent.Kafka, assign the partitions as soon as the handler returns, even if a new rebalance started meanwhile. If
            // the new rebalance already changed the group assignment, the handler is invoked again by a subsequent pass instead.
            if (assignmentMatches)
                ApplyAssignment(partitionOffsets);

            assignmentCompleted =
                assignmentGeneration == _rebalanceGeneration &&
                !_consumerGroup.IsRebalancing &&
                !_consumerGroup.IsRebalanceScheduled &&
                assignmentMatches;

            if (assignmentCompleted)
            {
                RefreshProvisionalOffsets();
                _partitionsAssigned = true;
                _consumerGroup.NotifyAssignmentComplete(this);
            }

            _assignmentInProgress = false;
            TryStartRevocation(out partitionsToRevoke);
        }

        if (partitionsToRevoke != null)
            ProcessRevocations(partitionsToRevoke);

        return assignmentCompleted;
    }

    private void AbortAssignment()
    {
        IReadOnlyCollection<TopicPartition>? partitionsToRevoke;

        lock (_assignmentStateLock)
        {
            _assignmentInProgress = false;
            TryStartRevocation(out partitionsToRevoke);
        }

        if (partitionsToRevoke != null)
            ProcessRevocations(partitionsToRevoke);
    }

    // Must be called holding the assignment state lock
    private void ResetAssignment()
    {
        _rebalanceGeneration++;
        _partitionsAssigned = false;
        _assignmentSuperseded = true;
        _notifiedPartitions.Clear();
        _manuallyAssignedPartitions.Clear();
        _assignment.Clear();
    }

    // Like Confluent.Kafka, don't revoke the partitions that were neither passed to the assigned handler nor manually assigned, and don't
    // revoke twice the ones that are already being revoked. Must be called holding the assignment state lock.
    private void QueueRevocation(IReadOnlyCollection<TopicPartition> topicPartitions)
    {
        _pendingRevocations.UnionWith(
            topicPartitions.Where(partition =>
                _notifiedPartitions.Contains(partition) ||
                _assignment.Contains(partition) && !_revokingPartitions.Contains(partition)));

        _notifiedPartitions.ExceptWith(topicPartitions);
        _manuallyAssignedPartitions.ExceptWith(topicPartitions);
    }

    // Must be called holding the assignment state lock
    private void ApplyAssignment(IEnumerable<TopicPartitionOffset> partitionOffsets)
    {
        foreach (TopicPartitionOffset partitionOffset in partitionOffsets)
        {
            if (!_assignment.Contains(partitionOffset.TopicPartition))
                _assignment.Add(partitionOffset.TopicPartition);

            TopicPartitionOffset startingOffset = GetStartingOffset(partitionOffset);
            Seek(startingOffset);

            if (partitionOffset.Offset == Offset.Stored || partitionOffset.Offset == Offset.Unset)
                _provisionalOffsets.Add(startingOffset);
        }
    }

    // The previous owner might commit until the rebalance completes, after the partitions were assigned. The partitions aren't consumed
    // before then, so the offset is the same instance unless it was changed by a seek or another assignment. Must be called holding the
    // assignment state lock.
    private void RefreshProvisionalOffsets()
    {
        foreach (TopicPartitionOffset provisionalOffset in _provisionalOffsets)
        {
            TopicPartitionOffset? committedOffset = _consumerGroup.GetCommittedOffset(provisionalOffset.TopicPartition);

            if (committedOffset != null &&
                ReferenceEquals(_currentOffsets.GetValueOrDefault(provisionalOffset.TopicPartition), provisionalOffset))
            {
                SetKnownCommittedOffset(committedOffset);
                Seek(committedOffset);
            }
        }

        _provisionalOffsets.Clear();
    }

    private bool TryStartRevocation([NotNullWhen(true)] out IReadOnlyCollection<TopicPartition>? topicPartitions)
    {
        if (_pendingRevocations.Count == 0 || _assignmentInProgress || _revocationInProgress)
        {
            topicPartitions = null;
            return false;
        }

        topicPartitions = [.. _pendingRevocations];
        _pendingRevocations.Clear();
        _revocationInProgress = true;
        _revokingPartitions = topicPartitions;

        return true;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Rethrown after the queued revocations")]
    private void ProcessRevocations(IReadOnlyCollection<TopicPartition> topicPartitions, bool throwFromPoll = false)
    {
        IReadOnlyCollection<TopicPartition>? nextRevocation = topicPartitions;
        ExceptionDispatchInfo? firstException = null;

        while (nextRevocation != null)
        {
            try
            {
                RevokePartitions(nextRevocation);
            }
            catch (Exception ex)
            {
                // A failing callback doesn't prevent the revocations queued meanwhile
                firstException ??= ExceptionDispatchInfo.Capture(ex);
            }

            lock (_assignmentStateLock)
            {
                _revocationInProgress = false;
                _revokingPartitions = [];

                // Stored before releasing the lock, or the poll could assign the partitions again before seeing the failure
                if (!TryStartRevocation(out nextRevocation) && throwFromPoll && firstException != null)
                    _rebalanceException = firstException.SourceException;
            }
        }

        firstException?.Throw();
    }

    // Like the real client, the offset of the first record produced at or after the timestamp, or the end if there's none. The
    // uncommitted transactional records aren't visible yet.
    private Offset GetOffsetForTimestamp(TopicPartitionTimestamp partitionTimestamp)
    {
        IInMemoryPartition partition = _topics.Get(partitionTimestamp.Topic, Config).Partitions[partitionTimestamp.Partition.Value];
        Offset offset = partition.FirstOffset;

        while (partition.TryPull(offset, out ConsumeResult<byte[]?, byte[]?>? result))
        {
            if (result.Message.Timestamp.UnixTimestampMs >= partitionTimestamp.Timestamp.UnixTimestampMs)
                return result.Offset;

            offset = result.Offset + 1;
        }

        return Offset.End;
    }

    private TopicPartitionOffset GetStartingOffset(TopicPartitionOffset topicPartitionOffset)
    {
        Offset offset = topicPartitionOffset.Offset;

        // Not considered special by the Confluent client
        bool isRelativeToEnd = offset <= EndRelativeOffsetsBase;

        if (!offset.IsSpecial && !isRelativeToEnd)
            return topicPartitionOffset;

        if (offset == Offset.Stored || offset == Offset.Unset)
        {
            TopicPartitionOffset? committedOffset = _consumerGroup.GetCommittedOffset(topicPartitionOffset.TopicPartition);

            if (committedOffset != null)
                SetKnownCommittedOffset(committedOffset);

            offset = committedOffset?.Offset ?? Offset.Unset;
        }

        IInMemoryTopic topic = _topics.Get(topicPartitionOffset.Topic, Config);

        if (offset == Offset.End)
        {
            offset = GetEndOffset(topic, topicPartitionOffset.Partition);
        }
        else if (isRelativeToEnd)
        {
            offset = Math.Max(
                topic.GetFirstOffset(topicPartitionOffset.Partition),
                GetEndOffset(topic, topicPartitionOffset.Partition) + (offset - EndRelativeOffsetsBase));
        }
        else if (offset.IsSpecial)
        {
            offset = topic.GetFirstOffset(topicPartitionOffset.Partition);
        }

        return new TopicPartitionOffset(topicPartitionOffset.TopicPartition, offset);
    }

    private bool IsPaused(string topic, Partition partition)
    {
        lock (_pausedPartitionsLock)
        {
            return _pausedPartitions.Contains(new TopicPartition(topic, partition));
        }
    }

    // Like in librdkafka, the first commit occurs once the first interval elapsed
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Ensures retry in next iteration")]
    private async Task AutoCommitAsync()
    {
        while (!IsDisposed)
        {
            await Task.Delay(_autoCommitIntervalMs).ConfigureAwait(false);

            try
            {
                AutoCommit(Commit);
            }
            catch (Exception)
            {
                // Ignore
            }
        }
    }

    // The lock lets the release of the partitions wait for the handler of the commit made by the timer
    private void AutoCommit(Func<List<TopicPartitionOffset>> commitFunction)
    {
        lock (_autoCommitLock)
        {
            List<TopicPartitionOffset> offsets = commitFunction.Invoke();

            if (offsets.Count == 0)
                return;

            OffsetsCommittedHandler?.Invoke(
                this,
                new CommittedOffsets(
                    [.. offsets.Select(offset => new TopicPartitionOffsetError(offset, new Error(ErrorCode.NoError)))],
                    new Error(ErrorCode.NoError)));
        }
    }

    // Must be called holding the offsets lock
    private void CommitCore(IReadOnlyCollection<TopicPartitionOffset> offsets)
    {
        _consumerGroup.Commit(offsets);

        foreach (TopicPartitionOffset offset in offsets)
        {
            _knownCommittedOffsets[offset.TopicPartition] = offset.Offset;
        }
    }

    private void SetKnownCommittedOffset(TopicPartitionOffset committedOffset)
    {
        lock (_offsetsLock)
        {
            _knownCommittedOffsets[committedOffset.TopicPartition] = committedOffset.Offset;
        }
    }

    // Must be called holding the assignment state lock
    private bool GetEofMessageIfNeeded(
        TopicPartitionOffset topicPartitionOffset,
        Offset endOffset,
        [NotNullWhen(true)] out ConsumeResult<byte[]?, byte[]?>? result)
    {
        _lastEofOffsets.TryAdd(topicPartitionOffset.TopicPartition, -1);

        Offset lastEofOffset = _lastEofOffsets[topicPartitionOffset.TopicPartition];

        if (lastEofOffset < topicPartitionOffset.Offset)
        {
            _lastEofOffsets[topicPartitionOffset.TopicPartition] = topicPartitionOffset.Offset;

            result = new ConsumeResult<byte[]?, byte[]?>
            {
                IsPartitionEOF = true,
                Offset = Math.Max(topicPartitionOffset.Offset, endOffset), // Past the aborted messages, which aren't returned
                Topic = topicPartitionOffset.Topic,
                Partition = topicPartitionOffset.Partition
            };

            return true;
        }

        result = null;
        return false;
    }

    private void CheckGroupIdNotEmpty()
    {
        if (string.IsNullOrEmpty(Config.GroupId))
            throw new ArgumentException("'group.id' configuration parameter is required and was not specified.");
    }

    // Like librdkafka, revoke the assignment of the consumer leaving the group, which the group's rebalance doesn't include. The manual
    // assignment of a consumer that isn't subscribed isn't revoked.
    private void RevokeAssignmentOnLeave(bool subscribed)
    {
        if (!subscribed)
            return;

        List<TopicPartition> partitionsToRevoke;

        lock (_assignmentStateLock)
        {
            _assignmentSuperseded = true;

            // Including the partitions that couldn't be assigned after the assigned handler returned, and the ones of a running handler,
            // which are revoked when it returns
            partitionsToRevoke = [.. _assignment.Union(_notifiedPartitions)];
        }

        OnPartitionsRevoked(partitionsToRevoke);
    }

    // Like librdkafka, which gets a new member id when it joins the group (again)
    private void SetMemberIdIfSubscribed()
    {
        if (MemberId.Length == 0 && _subscription.Count > 0)
            MemberId = Guid.NewGuid().ToString("N");
    }

    private void ClearClassicMemberId()
    {
        if (Config.GroupProtocol != GroupProtocol.Consumer)
            MemberId = "";
    }
}
