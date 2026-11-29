// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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

    private Guid _transactionalUniqueId = Guid.Empty;

    private int _pendingDeliveryReportsCount;

    private bool _isDisposed;

    public MockedConfluentProducer(
        ProducerConfig config,
        IInMemoryTopicCollection topics,
        IInMemoryTransactionManager transactionManager)
    {
        _config = Check.NotNull(config);
        _topics = Check.NotNull(topics);
        _transactionManager = Check.NotNull(transactionManager);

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

        // Counted before pushing, so that a concurrent flush can't return while the message is in the topic but not yet reported
        Interlocked.Increment(ref _pendingDeliveryReportsCount);

        try
        {
            int partitionIndex = PushToTopic(topicPartition, message, out Offset offset);

            // The real client invokes the delivery handler from its poll thread, to which the execution context of the caller (e.g. the
            // current activity) doesn't flow
            using AsyncFlowControl flowControl = ExecutionContext.SuppressFlow();

            Task.Run(() =>
                {
                    try
                    {
                        deliveryHandler?.Invoke(
                            new DeliveryReport<byte[]?, byte[]?>
                            {
                                Message = message,
                                Error = new Error(ErrorCode.NoError),
                                Topic = topicPartition.Topic,
                                Partition = new Partition(partitionIndex),
                                Offset = offset,
                                Timestamp = message.Timestamp,
                                Status = PersistenceStatus.Persisted
                            });
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _pendingDeliveryReportsCount);
                    }
                })
                .FireAndForget();
        }
        catch (Exception ex)
        {
            Interlocked.Decrement(ref _pendingDeliveryReportsCount);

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

    // Like the real client, waits for the delivery reports of the produced messages
    public int Flush(TimeSpan timeout)
    {
        SpinWait.SpinUntil(() => _pendingDeliveryReportsCount == 0, timeout);
        return _pendingDeliveryReportsCount;
    }

    public void Flush(CancellationToken cancellationToken = default)
    {
        // Nothing to flush
    }

    public void InitTransactions(TimeSpan timeout)
    {
        if (string.IsNullOrEmpty(_config.TransactionalId))
            throw new InvalidOperationException("Cannot initialize transactions without a transactional id.");

        if (_transactionalUniqueId != Guid.Empty)
            throw new InvalidOperationException("Transactions have been already initialized.");

        _transactionalUniqueId = _transactionManager.InitTransaction(_config.TransactionalId);
    }

    public void BeginTransaction() => _transactionManager.BeginTransaction(_transactionalUniqueId);

    public void CommitTransaction(TimeSpan timeout) => CommitTransaction();

    public void CommitTransaction() => _transactionManager.CommitTransaction(_transactionalUniqueId);

    public void AbortTransaction(TimeSpan timeout) => AbortTransaction();

    public void AbortTransaction() => _transactionManager.AbortTransaction(_transactionalUniqueId);

    public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) =>
        _transactionManager.SendOffsetsToTransaction(_transactionalUniqueId, offsets, groupMetadata);

    public void SetSaslCredentials(string username, string password) => throw new NotSupportedException();

    public void Dispose() => _isDisposed = true;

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
