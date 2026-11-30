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
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka.Mocks;

internal sealed class MockedConfluentProducer : IMockedConfluentProducer
{
    private readonly ProducerConfig _config;

    private readonly IInMemoryTopicCollection _topics;

    private readonly IInMemoryTransactionManager _transactionManager;

    private readonly ConcurrentDictionary<string, int> _lastPushedPartitionByTopic = [];

    private readonly List<Task> _pendingDeliveries = [];

    private readonly System.Threading.Lock _pendingDeliveriesLock = new();

    private readonly Func<Task> _waitDeliveryDelay;

    private TaskCompletionSource _purge = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Guid _transactionalUniqueId = Guid.Empty;

    private bool _isDisposed;

    public MockedConfluentProducer(
        ProducerConfig config,
        IInMemoryTopicCollection topics,
        IInMemoryTransactionManager transactionManager)
        : this(config, topics, transactionManager, static () => Task.CompletedTask)
    {
    }

    // Lets the tests control the delay before the delivery reports, for example to hold them until they are purged
    internal MockedConfluentProducer(
        ProducerConfig config,
        IInMemoryTopicCollection topics,
        IInMemoryTransactionManager transactionManager,
        Func<Task> waitDeliveryDelay)
    {
        _config = Check.NotNull(config);
        _topics = Check.NotNull(topics);
        _transactionManager = Check.NotNull(transactionManager);
        _waitDeliveryDelay = Check.NotNull(waitDeliveryDelay);

        Name = $"{config.ClientId ?? "mocked"}.{Guid.NewGuid():N}";
    }

    public Handle Handle => throw new NotSupportedException();

    public string Name { get; }

    internal Action<IProducer<byte[]?, byte[]?>, string>? StatisticsHandler { get; set; }

    public int AddBrokers(string brokers) => throw new NotSupportedException();

    public Task<DeliveryResult<byte[]?, byte[]?>> ProduceAsync(
        string topic,
        Message<byte[]?, byte[]?> message,
        CancellationToken cancellationToken = default) =>
        ProduceAsync(new TopicPartition(topic, Partition.Any), message, cancellationToken);

    public Task<DeliveryResult<byte[]?, byte[]?>> ProduceAsync(
        TopicPartition topicPartition,
        Message<byte[]?, byte[]?> message,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(message);
        Check.ThrowObjectDisposedIf(_isDisposed, this);
        EnsureTransactionPending(topicPartition, message);

        int partitionIndex = PushToTopic(topicPartition, message, out Offset offset);

        return Task.FromResult(
            new DeliveryResult<byte[]?, byte[]?>
            {
                Message = message,
                Topic = topicPartition.Topic,
                Partition = new Partition(partitionIndex),
                Offset = offset,
                Timestamp = message.Timestamp,
                Status = PersistenceStatus.Persisted
            });
    }

    public void Produce(
        string topic,
        Message<byte[]?, byte[]?> message,
        Action<DeliveryReport<byte[]?, byte[]?>>? deliveryHandler = null) =>
        throw new NotSupportedException();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception forwarded to callback")]
    public void Produce(
        TopicPartition topicPartition,
        Message<byte[]?, byte[]?> message,
        Action<DeliveryReport<byte[]?, byte[]?>>? deliveryHandler = null)
    {
        Check.NotNull(message);
        Check.ThrowObjectDisposedIf(_isDisposed, this);
        EnsureTransactionPending(topicPartition, message);

        // Like the real client
        if (deliveryHandler != null && _config.EnableDeliveryReports == false)
            throw new InvalidOperationException("A delivery handler was specified, but delivery reports are disabled.");

        // Registered before pushing, so that a concurrent flush can't return while the message is in the topic but not yet reported
        TaskCompletionSource delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task purge;

        lock (_pendingDeliveriesLock)
        {
            _pendingDeliveries.RemoveAll(pendingDelivery => pendingDelivery.IsCompleted);
            _pendingDeliveries.Add(delivered.Task);
            purge = _purge.Task;
        }

        try
        {
            int partitionIndex = PushToTopic(topicPartition, message, out Offset offset);

            // The real client invokes the delivery handler from its poll thread, to which the execution context of the caller (e.g. the
            // current activity) doesn't flow
            using AsyncFlowControl flowControl = ExecutionContext.SuppressFlow();

            Task.Run(async () =>
                {
                    try
                    {
                        // Like librdkafka, which reports the purged messages without waiting for the broker
                        await Task.WhenAny(_waitDeliveryDelay(), purge).ConfigureAwait(false);

                        bool isPurged = purge.IsCompleted;

                        deliveryHandler?.Invoke(
                            new DeliveryReport<byte[]?, byte[]?>
                            {
                                Message = message,
                                Error = new Error(isPurged ? ErrorCode.Local_PurgeInflight : ErrorCode.NoError),
                                Topic = topicPartition.Topic,
                                Partition = new Partition(partitionIndex),
                                Offset = isPurged ? Offset.Unset : offset,
                                Timestamp = message.Timestamp,
                                Status = isPurged ? PersistenceStatus.PossiblyPersisted : PersistenceStatus.Persisted
                            });
                    }
                    finally
                    {
                        delivered.SetResult();
                    }
                })
                .FireAndForget();
        }
        catch (Exception ex)
        {
            delivered.TrySetResult();

            deliveryHandler?.Invoke(
                new DeliveryReport<byte[]?, byte[]?>
                {
                    Message = message,
                    Error = new Error(ErrorCode.Unknown, ex.ToString(), false),
                    Topic = topicPartition.Topic,
                    Status = PersistenceStatus.NotPersisted
                });
        }
    }

    public int Poll(TimeSpan timeout) => throw new NotSupportedException();

    // Like the real client, wait until the delivery handlers have been invoked
    public int Flush(TimeSpan timeout) => FlushCore(GetTimeoutMilliseconds(timeout));

    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Synchronous like the real client")]
    public void Flush(CancellationToken cancellationToken = default) =>
        Task.WaitAny([Task.WhenAll(GetPendingDeliveries())], cancellationToken);

    public void InitTransactions(TimeSpan timeout)
    {
        if (string.IsNullOrEmpty(_config.TransactionalId))
            throw new InvalidOperationException("Cannot initialize transactions without a transactional id.");

        if (_transactionalUniqueId != Guid.Empty)
            throw new InvalidOperationException("Transactions have been already initialized.");

        _transactionalUniqueId = _transactionManager.InitTransaction(_config.TransactionalId);
    }

    public void BeginTransaction() => _transactionManager.BeginTransaction(_transactionalUniqueId);

    // Like the real client, wait until the delivery handlers have been invoked before committing
    public void CommitTransaction(TimeSpan timeout)
    {
        if (FlushCore(GetTimeoutMilliseconds(timeout)) > 0)
        {
            throw new KafkaRetriableException(
                new Error(ErrorCode.Local_TimedOut, "Failed to flush all the produced messages before committing."));
        }

        _transactionManager.CommitTransaction(_transactionalUniqueId);
    }

    public void CommitTransaction()
    {
        Flush();
        _transactionManager.CommitTransaction(_transactionalUniqueId);
    }

    // Like the real client, purge the messages still in flight and wait until their delivery handlers have been invoked before aborting
    public void AbortTransaction(TimeSpan timeout)
    {
        int timeoutMilliseconds = GetTimeoutMilliseconds(timeout);

        PurgePendingDeliveries();

        if (FlushCore(timeoutMilliseconds) > 0)
        {
            throw new KafkaRetriableException(
                new Error(ErrorCode.Local_TimedOut, "Failed to flush all the produced messages before aborting."));
        }

        _transactionManager.AbortTransaction(_transactionalUniqueId);
    }

    public void AbortTransaction()
    {
        PurgePendingDeliveries();
        Flush();
        _transactionManager.AbortTransaction(_transactionalUniqueId);
    }

    public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) =>
        _transactionManager.SendOffsetsToTransaction(_transactionalUniqueId, offsets, groupMetadata);

    public void SetSaslCredentials(string username, string password) => throw new NotSupportedException();

    public void Dispose() => _isDisposed = true;

    // Like the real client, which converts the timeout with a checked conversion before doing anything else
    private static int GetTimeoutMilliseconds(TimeSpan timeout) => checked((int)timeout.TotalMilliseconds);

    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Synchronous like the real client")]
    private int FlushCore(int timeoutMilliseconds)
    {
        Task[] pendingDeliveries = GetPendingDeliveries();
        Task.WaitAny([Task.WhenAll(pendingDeliveries)], timeoutMilliseconds);

        return pendingDeliveries.Count(pendingDelivery => !pendingDelivery.IsCompleted);
    }

    private Task[] GetPendingDeliveries()
    {
        lock (_pendingDeliveriesLock)
        {
            return [.. _pendingDeliveries];
        }
    }

    // The deliveries pending when the purge task completes report the message as purged
    private void PurgePendingDeliveries()
    {
        lock (_pendingDeliveriesLock)
        {
            _purge.SetResult();
            _purge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void EnsureTransactionPending(TopicPartition topicPartition, Message<byte[]?, byte[]?> message)
    {
        // Like librdkafka, which allows a transactional producer to produce only during a transaction
        if (string.IsNullOrEmpty(_config.TransactionalId) || _transactionManager.IsTransactionPending(_transactionalUniqueId))
            return;

        throw new ProduceException<byte[]?, byte[]?>(
            new Error(ErrorCode.Local_State, "Producing not allowed outside a transaction."),
            new DeliveryResult<byte[]?, byte[]?>
            {
                Message = message,
                TopicPartitionOffset = new TopicPartitionOffset(topicPartition, Offset.Unset),
                Status = PersistenceStatus.NotPersisted
            });
    }

    private int GetPartitionIndex(IInMemoryTopic topic, byte[]? messageKey)
    {
        if (messageKey == null || messageKey.Length == 0)
            return GetNextRoundRobinPartition(topic);

        return messageKey[^1] % topic.Partitions.Count;
    }

    private int PushToTopic(TopicPartition topicPartition, Message<byte[]?, byte[]?> message, out Offset offset)
    {
        IInMemoryTopic inMemoryTopic = _topics.Get(topicPartition.Topic, _config);

        int partitionIndex = topicPartition.Partition == Partition.Any
            ? GetPartitionIndex(inMemoryTopic, message.Key)
            : topicPartition.Partition.Value;

        Guid transactionalUniqueId = _transactionManager.IsTransactionPending(_transactionalUniqueId) ? _transactionalUniqueId : Guid.Empty;

        offset = inMemoryTopic.Push(partitionIndex, message, transactionalUniqueId);
        return partitionIndex;
    }

    private int GetNextRoundRobinPartition(IInMemoryTopic topic) =>
        _lastPushedPartitionByTopic.AddOrUpdate(
            topic.Name,
            _ => 0,
            (_, lastPushedPartition) => (lastPushedPartition + 1) % topic.Partitions.Count);
}
