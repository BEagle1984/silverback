// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Messaging.Broker.Kafka.Mocks.Rebalance;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka.Mocks;

// The simulated delays elapse in real time, like the ones of the MockedConfluentConsumer
internal sealed class MockedConsumerGroup : IInternalMockedConsumerGroup, IDisposable
{
    private static readonly SimpleRebalanceStrategy SimpleRebalanceStrategy = new();

    private static readonly CooperativeStickyRebalanceStrategy CooperativeStickyRebalanceStrategy = new();

    // Assignment reads must remain possible while a rebalance holds the subscriptions semaphore
    private readonly System.Threading.Lock _stateLock = new();

    private readonly Dictionary<IMockedConfluentConsumer, PartitionAssignment> _partitionAssignments = [];

    private readonly List<ConsumerSubscription> _subscriptions = [];

    private readonly List<SubscribedConsumer> _subscribedConsumers = [];

    private readonly List<IMockedConfluentConsumer> _manuallyAssignedConsumers = [];

    private readonly ConcurrentDictionary<TopicPartition, TopicPartitionOffset> _committedOffsets = new();

    private readonly IInMemoryTopicCollection _topicCollection;

    private readonly SemaphoreSlim _subscriptionsChangeSemaphore = new(1, 1);

    // Serializes the rebalances, since the subscriptions semaphore is released while the revoked callbacks run
    private readonly SemaphoreSlim _rebalanceSemaphore = new(1, 1);

    // Invalidate drain checks that inspected an older group snapshot
    private long _stateVersion;

    public MockedConsumerGroup(string groupId, string bootstrapServers, IInMemoryTopicCollection topicCollection)
    {
        GroupId = Check.NotNull(groupId);
        BootstrapServers = Check.NotNull(bootstrapServers);
        _topicCollection = Check.NotNull(topicCollection);
    }

    public string GroupId { get; }

    public string BootstrapServers { get; }

    public IReadOnlyCollection<TopicPartitionOffset> CommittedOffsets => _committedOffsets.Values.AsReadOnlyCollection();

    public bool IsRebalancing { get; private set; } = true;

    public bool IsRebalanceScheduled { get; private set; }

    public void Subscribe(IMockedConfluentConsumer consumer, IEnumerable<string> topics)
    {
        try
        {
            _subscriptionsChangeSemaphore.Wait();

            lock (_stateLock)
            {
                // A consumer changing its subscription remains a member of the group and keeps its assignment, so that the partitions are
                // revoked by the rebalance
                if (_partitionAssignments.GetValueOrDefault(consumer) is not SubscriptionPartitionAssignment)
                    UnsubscribeCore(consumer);

                _subscriptions.RemoveAll(subscription => subscription.Consumer == consumer);

                foreach (string topic in topics)
                {
                    _subscriptions.Add(new ConsumerSubscription((MockedConfluentConsumer)consumer, topic));
                }

                if (!_subscribedConsumers.Exists(subscribedConsumer => subscribedConsumer.Consumer == consumer))
                    _subscribedConsumers.Add(new SubscribedConsumer((MockedConfluentConsumer)consumer));

                _stateVersion++;
                Rebalance();
            }
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    public void Unsubscribe(IMockedConfluentConsumer consumer)
    {
        try
        {
            _subscriptionsChangeSemaphore.Wait();

            lock (_stateLock)
            {
                UnsubscribeCore(consumer);

                _stateVersion++;
                Rebalance();
            }
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    public void Assign(IMockedConfluentConsumer consumer, IEnumerable<TopicPartition> partitions)
    {
        try
        {
            _subscriptionsChangeSemaphore.Wait();

            lock (_stateLock)
            {
                UnassignCore(consumer);

                _partitionAssignments[consumer] = new ManualPartitionAssignment((MockedConfluentConsumer)consumer);

                foreach (TopicPartition topicPartition in partitions)
                {
                    _partitionAssignments[consumer].Partitions.Add(topicPartition);
                }

                _manuallyAssignedConsumers.Add(consumer);

                _stateVersion++;
                Rebalance();
            }
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    public void Unassign(IMockedConfluentConsumer consumer)
    {
        try
        {
            _subscriptionsChangeSemaphore.Wait();

            lock (_stateLock)
            {
                UnassignCore(consumer);

                _stateVersion++;
                Rebalance();
            }
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    public void Remove(IMockedConfluentConsumer consumer)
    {
        try
        {
            _subscriptionsChangeSemaphore.Wait();

            lock (_stateLock)
            {
                bool removed = false;

                if (_manuallyAssignedConsumers.Contains(consumer))
                {
                    UnassignCore(consumer);
                    removed = true;
                }

                if (_subscribedConsumers.Exists(subscribedConsumer => subscribedConsumer.Consumer == consumer))
                {
                    UnsubscribeCore(consumer);
                    removed = true;
                }

                // A consumer that already left the group (e.g. unsubscribed before closing) doesn't trigger another rebalance
                if (!removed)
                    return;

                _stateVersion++;
                Rebalance();
            }
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    public void LoseAssignment(TopicPartition topicPartition)
    {
        try
        {
            _subscriptionsChangeSemaphore.Wait();

            SubscriptionPartitionAssignment assignment;

            lock (_stateLock)
            {
                assignment = _partitionAssignments.Values.OfType<SubscriptionPartitionAssignment>()
                    .Single(partitionAssignment => partitionAssignment.Partitions.Contains(topicPartition));
                assignment.Partitions.Clear();

                _stateVersion++;
                Rebalance();
            }

            // Without holding the group-state lock, which the consumer takes while holding its own, and after scheduling the rebalance,
            // or the consumer could be assigned its previous partitions right away
            ((MockedConfluentConsumer)assignment.Consumer).OnAssignmentLost();
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    public void Commit(IEnumerable<TopicPartitionOffset> offsets)
    {
        foreach (TopicPartitionOffset offset in offsets)
        {
            _committedOffsets.AddOrUpdate(
                offset.TopicPartition,
                _ => offset,
                (_, _) => offset);
        }
    }

    public void Rebalance()
    {
        lock (_stateLock)
        {
            if (IsRebalanceScheduled)
                return;

            IsRebalanceScheduled = true;
        }

        // Rebalance asynchronously to mimic the real Kafka
        Task.Run(async () =>
        {
            await Task.Delay(50).ConfigureAwait(false);
            await RebalanceAsync().ConfigureAwait(false);
        }).FireAndForget();
    }

    // Like librdkafka refreshing the metadata, a new topic matching a pattern triggers a rebalance (right away, to keep the tests fast).
    // A topic subscribed by name is instead created and assigned by the rebalance triggered by the subscription.
    public void OnTopicCreated(IInMemoryTopic topic)
    {
        if (!IsSameCluster(topic))
            return;

        lock (_stateLock)
        {
            if (_subscriptions.Exists(subscription => subscription.Topic == topic.Name) ||
                !_subscriptions.Exists(subscription =>
                    KafkaTopicPattern.IsPattern(subscription.Topic) && subscription.IsMatch(topic.Name)))
            {
                return;
            }

            // Scheduled while holding the lock, so that a concurrent drain check can't see the new version without the rebalance
            _stateVersion++;
            Rebalance();
        }
    }

    public IReadOnlyCollection<TopicPartition> GetAssignment(IMockedConfluentConsumer consumer)
    {
        lock (_stateLock)
        {
            return _partitionAssignments.TryGetValue(consumer, out PartitionAssignment? assignment)
                ? [.. assignment.Partitions]
                : [];
        }
    }

    public TopicPartitionOffset? GetCommittedOffset(TopicPartition topicPartition) =>
        _committedOffsets.GetValueOrDefault(topicPartition);

    public long GetCommittedOffsetsCount(string topic) =>
        _committedOffsets.Values.Where(offset => offset.Topic == topic).Sum(offset => offset.Offset);

    public ValueTask WaitUntilAllMessagesAreConsumedAsync(IReadOnlyCollection<string> topicNames, CancellationToken cancellationToken = default) =>
        WaitUntilAllMessagesCoreAsync(topicNames, false, cancellationToken);

    public ValueTask WaitUntilAllMessagesAreCommittedAsync(IReadOnlyCollection<string> topicNames, CancellationToken cancellationToken = default) =>
        WaitUntilAllMessagesCoreAsync(topicNames, true, cancellationToken);

    public void NotifyAssignmentComplete(MockedConfluentConsumer consumer)
    {
        TaskCompletionSource<bool>? completion;

        lock (_stateLock)
        {
            completion = _subscribedConsumers.SingleOrDefault(subscribedConsumer => subscribedConsumer.Consumer == consumer)?
                .PartitionsAssignedTaskCompletionSource;
        }

        completion?.TrySetResult(true);
    }

    public void Dispose()
    {
        _subscriptionsChangeSemaphore.Dispose();
        _rebalanceSemaphore.Dispose();
    }

    private async ValueTask WaitUntilAllMessagesCoreAsync(IReadOnlyCollection<string> topicNames, bool waitForCommit, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            MockedConfluentConsumer[] consumers;
            long stateVersion;

            lock (_stateLock)
            {
                consumers =
                [
                    .. _subscribedConsumers.Select(consumer => consumer.Consumer),
                    .. _manuallyAssignedConsumers.Cast<MockedConfluentConsumer>()
                ];
                stateVersion = _stateVersion;
            }

            if (consumers.All(consumer => HasFinishedConsuming(consumer, topicNames, waitForCommit)))
            {
                lock (_stateLock)
                {
                    if (stateVersion == _stateVersion &&
                        (consumers.Length == 0 || !IsRebalancing && !IsRebalanceScheduled))
                    {
                        return;
                    }
                }
            }

            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RebalanceAsync()
    {
        await _rebalanceSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            (SubscribedConsumer[] Consumers, RebalanceResult Result)? rebalance = await ComputeRebalanceAsync().ConfigureAwait(false);

            if (rebalance == null)
                return;

            // The callbacks run without holding the subscriptions semaphore, because they might wait for another consumer
            // to leave the group (e.g. the KafkaConsumer waits for its consume loop to stop). A membership change occurring
            // in the meantime schedules a new rebalance, like in the real Kafka.
            InvokePartitionsRevokedCallbacks(rebalance.Value.Consumers, rebalance.Value.Result);

            await CompleteRebalanceAsync().ConfigureAwait(false);
        }
        finally
        {
            _rebalanceSemaphore.Release();
        }
    }

    private async Task<(SubscribedConsumer[] Consumers, RebalanceResult Result)?> ComputeRebalanceAsync()
    {
        await _subscriptionsChangeSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            SubscribedConsumer[] consumers;

            lock (_stateLock)
            {
                IsRebalanceScheduled = false;
                IsRebalancing = true;
                _stateVersion++;

                if (_subscriptions.Count == 0)
                {
                    IsRebalancing = false;
                    return null;
                }

                consumers = [.. _subscribedConsumers];
            }

            foreach (SubscribedConsumer consumer in consumers)
            {
                // Invalidate in-flight assignment without holding the group-state lock
                consumer.Consumer.OnRebalancing();
                TaskCompletionSource<bool> previousCompletion;

                lock (_stateLock)
                {
                    previousCompletion = consumer.PartitionsAssignedTaskCompletionSource;
                    consumer.PartitionsAssignedTaskCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                previousCompletion.TrySetCanceled();
            }

            IReadOnlyList<TopicPartition> partitionsToAssign = GetPartitionsToAssign();

            lock (_stateLock)
            {
                EnsurePartitionAssignmentsDictionaryIsInitialized();
                List<SubscriptionPartitionAssignment> subscriptionPartitionAssignments =
                    [.. _partitionAssignments.Values.OfType<SubscriptionPartitionAssignment>()];
                RebalanceResult result = GetAssignmentStrategy() switch
                {
                    PartitionAssignmentStrategy.CooperativeSticky =>
                        CooperativeStickyRebalanceStrategy.Rebalance(partitionsToAssign, subscriptionPartitionAssignments),

                    // RoundRobin and Range aren't fully implemented, but both use eager revocation in the mock
                    _ => SimpleRebalanceStrategy.Rebalance(partitionsToAssign, subscriptionPartitionAssignments)
                };

                return (consumers, result);
            }
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    private async Task CompleteRebalanceAsync()
    {
        await _subscriptionsChangeSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            // Give the MockedConfluentConsumers time to realize the partitions have been revoked and return from the Consume
            await Task.Delay(20).ConfigureAwait(false);

            IsRebalancing = false;

            await WaitUntilPartitionsAssignedAsync().ConfigureAwait(false);
        }
        finally
        {
            _subscriptionsChangeSemaphore.Release();
        }
    }

    private void UnsubscribeCore(IMockedConfluentConsumer consumer)
    {
        _partitionAssignments.Remove(consumer);
        _subscriptions.RemoveAll(subscription => subscription.Consumer == consumer);

        SubscribedConsumer? subscribedConsumer =
            _subscribedConsumers.SingleOrDefault(subscribedConsumer => subscribedConsumer.Consumer == consumer);

        if (subscribedConsumer != null)
        {
            subscribedConsumer.PartitionsAssignedTaskCompletionSource.TrySetCanceled();
            _subscribedConsumers.Remove(subscribedConsumer);
        }
    }

    private void UnassignCore(IMockedConfluentConsumer consumer)
    {
        _partitionAssignments.Remove(consumer);
        _manuallyAssignedConsumers.Remove(consumer);
    }

    private void EnsurePartitionAssignmentsDictionaryIsInitialized() =>
        _subscriptions
            .Select(subscription => subscription.Consumer)
            .Where(consumer => !_partitionAssignments.ContainsKey(consumer))
            .ForEach(consumer =>
            {
                _partitionAssignments[consumer] = new SubscriptionPartitionAssignment(consumer);
            });

    private PartitionAssignmentStrategy GetAssignmentStrategy()
    {
        if (_subscriptions.TrueForAll(subscription => subscription.Consumer.Config.PartitionAssignmentStrategy.HasValue &&
                                                      subscription.Consumer.Config.PartitionAssignmentStrategy.Value.HasFlag(PartitionAssignmentStrategy.CooperativeSticky)))
        {
            return PartitionAssignmentStrategy.CooperativeSticky;
        }

        if (_subscriptions.TrueForAll(subscription => subscription.Consumer.Config.PartitionAssignmentStrategy.HasValue &&
                                                      subscription.Consumer.Config.PartitionAssignmentStrategy.Value.HasFlag(PartitionAssignmentStrategy.RoundRobin)))
        {
            return PartitionAssignmentStrategy.RoundRobin;
        }

        return PartitionAssignmentStrategy.Range;
    }

    private List<TopicPartition> GetPartitionsToAssign() =>
    [
        .. _subscriptions.SelectMany(GetSubscribedTopics)
            .Distinct()
            .SelectMany(topic =>
                topic.Partitions.Select(partition => new TopicPartition(topic.Name, partition.Partition)))
    ];

    // A topic name creates the topic, while a pattern matches the existing topics only
    private IEnumerable<IInMemoryTopic> GetSubscribedTopics(ConsumerSubscription subscription) =>
        KafkaTopicPattern.IsPattern(subscription.Topic)
            ? _topicCollection
                .Where(topic => IsSameCluster(topic) && subscription.IsMatch(topic.Name))
                .OrderBy(topic => topic.Name, StringComparer.Ordinal)
            : [_topicCollection.Get(subscription.Topic, BootstrapServers)];

    // The topics collection compares the bootstrap servers ignoring the case
    private bool IsSameCluster(IInMemoryTopic topic) =>
        string.Equals(topic.BootstrapServers, BootstrapServers, StringComparison.OrdinalIgnoreCase);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failing callback must not affect the other consumers")]
    private void InvokePartitionsRevokedCallbacks(SubscribedConsumer[] consumers, RebalanceResult result)
    {
        foreach (SubscribedConsumer consumer in consumers)
        {
            // Skip the consumers that left the group while a previous callback was running
            if (result.RevokedPartitions.TryGetValue(
                    consumer.Consumer,
                    out IReadOnlyCollection<TopicPartition>? revokedPartitions) &&
                revokedPartitions.Count > 0 &&
                IsSubscribed(consumer))
            {
                try
                {
                    consumer.Consumer.OnPartitionsRevoked(revokedPartitions);
                }
                catch (Exception)
                {
                    // Like in the real Kafka, a failing callback (e.g. of a consumer being disconnected, which rejects the calls from
                    // other threads) only affects its own consumer: the others are still revoked and the rebalance completes
                }
            }
        }
    }

    private bool IsSubscribed(SubscribedConsumer consumer)
    {
        lock (_stateLock)
        {
            return _subscribedConsumers.Contains(consumer);
        }
    }

    private Task<Task[]> WaitUntilPartitionsAssignedAsync()
    {
        Task[] assignmentTasks;

        lock (_stateLock)
        {
            assignmentTasks = [.. _subscribedConsumers.Select(consumer => consumer.PartitionsAssignedTaskCompletionSource.Task)];
        }

        return Task.WhenAll(assignmentTasks.Select(task => Task.WhenAny(task, Task.Delay(100))));
    }

    private bool HasFinishedConsuming(MockedConfluentConsumer consumer, IReadOnlyCollection<string> topicNames, bool waitForCommit)
    {
        if (consumer.IsDisposed)
            return true;

        if (!consumer.TryGetAssignment(out IReadOnlyCollection<TopicPartition> assignment))
            return false;

        return assignment
            .Where(partition => topicNames.Count == 0 || topicNames.Any(topicName =>
                KafkaTopicPattern.IsMatch(topicName, partition.Topic, KafkaTopicPattern.IsFullMatchRequired(consumer.Config.GroupProtocol))))
            .All(topicPartition =>
            {
                IInMemoryTopic topic = _topicCollection.Get(topicPartition.Topic, consumer.Config);
                Offset lastOffset = topic.Partitions[topicPartition.Partition].LastOffset;

                if (lastOffset < 0)
                    return true;

                TopicPartitionOffset? offset = waitForCommit
                    ? GetCommittedOffset(topicPartition)
                    : consumer.GetStoredOffset(topicPartition);

                return offset != null && offset.Offset > lastOffset;
            });
    }

    private sealed class SubscribedConsumer
    {
        public SubscribedConsumer(MockedConfluentConsumer consumer)
        {
            Consumer = consumer;
        }

        public MockedConfluentConsumer Consumer { get; }

        public TaskCompletionSource<bool> PartitionsAssignedTaskCompletionSource { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ConsumerSubscription
    {
        public ConsumerSubscription(MockedConfluentConsumer consumer, string topic)
        {
            Consumer = consumer;
            Topic = topic;
        }

        public MockedConfluentConsumer Consumer { get; }

        public string Topic { get; }

        // Like the broker, the consumer protocol requires the pattern to match the entire topic name
        public bool IsMatch(string topic) =>
            KafkaTopicPattern.IsMatch(Topic, topic, KafkaTopicPattern.IsFullMatchRequired(Consumer.Config.GroupProtocol));
    }
}
