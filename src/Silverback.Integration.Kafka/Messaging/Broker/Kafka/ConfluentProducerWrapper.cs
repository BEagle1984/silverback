// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

internal class ConfluentProducerWrapper : BrokerClient, IConfluentProducerWrapper
{
    private readonly IConfluentProducerBuilder _producerBuilder;

    private readonly ISilverbackLogger<ConfluentProducerWrapper> _logger;

    private readonly System.Threading.Lock _confluentProducerLock = new();

    private ConfluentProducerInstance? _confluentProducerInstance;

    // The transactions are initialized per producer instance: the producer recreated after a fatal error or a reconnect isn't
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Same instance as _confluentProducerInstance")]
    private IProducer<byte[]?, byte[]?>? _transactionsInitializedProducer;

    public ConfluentProducerWrapper(
        string name,
        IConfluentProducerBuilder producerBuilder,
        KafkaProducerConfiguration configuration,
        IBrokerClientCallbacksInvoker brokerClientCallbacksInvoker,
        TimeProvider timeProvider,
        ISilverbackLogger<ConfluentProducerWrapper> logger)
        : base(name, timeProvider, logger)
    {
        Configuration = Check.NotNull(configuration);
        Check.NotNull(brokerClientCallbacksInvoker);
        _logger = Check.NotNull(logger);

        _producerBuilder = Check.NotNull(producerBuilder)
            .SetConfiguration(configuration.ToConfluentConfig())
            .SetEventsHandlers(this, brokerClientCallbacksInvoker, Check.NotNull(logger));
    }

    /// <summary>
    ///     A delivery pending in a Confluent producer instance, which is completed only once.
    /// </summary>
    internal interface IPendingDelivery
    {
        /// <summary>
        ///     Fails the delivery because the producer was disposed, unless it's already completed.
        /// </summary>
        /// <returns>
        ///     A value indicating whether the delivery was failed.
        /// </returns>
        bool Fail();

        /// <summary>
        ///     Marks the delivery as completed and stops tracking it, unless it's already completed.
        /// </summary>
        /// <returns>
        ///     A value indicating whether the delivery was marked as completed.
        /// </returns>
        bool TryComplete();
    }

    public KafkaProducerConfiguration Configuration { get; }

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    public KafkaProducer Producer
    {
        get => field ?? throw new InvalidOperationException("The producer is not initialized yet.");
        set => field = Check.NotNull(value);
    }

    public void Produce(TopicPartition topicPartition, Message<byte[]?, byte[]?> message, Action<DeliveryReport<byte[]?, byte[]?>> deliveryHandler)
    {
        ConfluentProducerInstance confluentProducerInstance = EnsureConnected();

        try
        {
            confluentProducerInstance.Produce(
                topicPartition,
                message,
                deliveryReport => LifecycleCallScope.InvokeCallback(this, deliveryHandler, deliveryReport));
        }
        catch (KafkaException exception) when (exception.Error.IsFatal)
        {
            DisposeFailedConfluentProducer(confluentProducerInstance.ConfluentProducer);

            throw;
        }
    }

    public async Task<DeliveryResult<byte[]?, byte[]?>> ProduceAsync(
        TopicPartition topicPartition,
        Message<byte[]?, byte[]?> message,
        CancellationToken cancellationToken)
    {
        ConfluentProducerInstance confluentProducerInstance = EnsureConnected();

        try
        {
            return await confluentProducerInstance.ProduceAsync(topicPartition, message, cancellationToken).ConfigureAwait(false);
        }
        catch (KafkaException exception) when (exception.Error.IsFatal)
        {
            DisposeFailedConfluentProducer(confluentProducerInstance.ConfluentProducer);

            throw;
        }
    }

    public void InitTransactions()
    {
        IProducer<byte[]?, byte[]?> confluentProducer = EnsureConnected().ConfluentProducer;

        try
        {
            InitTransactionsCore(confluentProducer);
        }
        catch (KafkaException exception) when (exception.Error.IsFatal)
        {
            DisposeFailedConfluentProducer(confluentProducer);

            throw;
        }
    }

    public void BeginTransaction()
    {
        IProducer<byte[]?, byte[]?> confluentProducer = EnsureConnected().ConfluentProducer;

        try
        {
            // The producer recreated after a fatal error or a reconnect must be initialized again
            InitTransactionsCore(confluentProducer);

            confluentProducer.BeginTransaction();
            _logger.LogTransactionStarted(this);
        }
        catch (KafkaException exception) when (exception.Error.IsFatal)
        {
            DisposeFailedConfluentProducer(confluentProducer);

            throw;
        }
    }

    public void CommitTransaction()
    {
        IProducer<byte[]?, byte[]?> confluentProducer = EnsureConnected().ConfluentProducer;

        try
        {
            confluentProducer.CommitTransaction(Configuration.TransactionCommitTimeout);
            _logger.LogTransactionCommitted(this);
        }
        catch (KafkaException exception) when (exception.Error.IsFatal)
        {
            DisposeFailedConfluentProducer(confluentProducer);

            throw;
        }
    }

    public void AbortTransaction()
    {
        IProducer<byte[]?, byte[]?> confluentProducer = EnsureConnected().ConfluentProducer;

        try
        {
            confluentProducer.AbortTransaction(Configuration.TransactionAbortTimeout);
            _logger.LogTransactionAborted(this);
        }
        catch (KafkaException exception) when (exception.Error.IsFatal)
        {
            DisposeFailedConfluentProducer(confluentProducer);

            throw;
        }
    }

    public void SendOffsetsToTransaction(IReadOnlyCollection<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata)
    {
        IProducer<byte[]?, byte[]?> confluentProducer = EnsureConnected().ConfluentProducer;

        try
        {
            confluentProducer.SendOffsetsToTransaction(offsets, groupMetadata, Configuration.SendOffsetToTransactionTimeout);

            foreach (TopicPartitionOffset offset in offsets)
            {
                _logger.LogOffsetSentToTransaction(this, offset);
            }
        }
        catch (KafkaException exception) when (exception.Error.IsFatal)
        {
            DisposeFailedConfluentProducer(confluentProducer);

            throw;
        }
    }

    protected override ValueTask ConnectCoreAsync()
    {
        lock (_confluentProducerLock)
        {
            _confluentProducerInstance = CreateConfluentProducerInstance();
        }

        return default;
    }

    protected override ValueTask DisconnectCoreAsync()
    {
        ConfluentProducerInstance? confluentProducerInstance;

        lock (_confluentProducerLock)
        {
            confluentProducerInstance = _confluentProducerInstance;
            _confluentProducerInstance = null;
            _transactionsInitializedProducer = null;
        }

        if (confluentProducerInstance == null)
            return default;

        int queuedMessagesCount;
        int failedDeliveriesCount;

        try
        {
            queuedMessagesCount = confluentProducerInstance.ConfluentProducer.Flush(Configuration.FlushTimeout);
        }
        finally
        {
            failedDeliveriesCount = confluentProducerInstance.DisposeAndFailPendingDeliveries();
        }

        // Without the delivery reports nothing is tracked, and the outcome of the messages still queued is lost with the disposal
        int unacknowledgedMessagesCount = Configuration.AreDeliveryReportsEnabled ? failedDeliveriesCount : queuedMessagesCount;

        if (unacknowledgedMessagesCount > 0)
            _logger.LogProducerFlushTimeout(this, unacknowledgedMessagesCount);

        return default;
    }

    // The failed deliveries are reported as possibly persisted: the message might have been written, with only its acknowledgement lost
    private static Error CreateProducerDisposedError() =>
        new(ErrorCode.Local_Destroy, "The producer was disposed before the message was acknowledged.");

    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "The status can change concurrently")]
    private ConfluentProducerInstance EnsureConnected()
    {
        if (Status != ClientStatus.Initialized)
            throw new InvalidOperationException("The producer is not connected.");

        ConfluentProducerInstance? confluentProducerInstance = _confluentProducerInstance;

        if (confluentProducerInstance != null)
            return confluentProducerInstance;

        lock (_confluentProducerLock)
        {
            // Check again inside the lock, to avoid recreating the producer while disconnecting
            if (Status != ClientStatus.Initialized)
                throw new InvalidOperationException("The producer is not connected.");

            // Recreate the producer disposed after a fatal error
            return _confluentProducerInstance ??= CreateConfluentProducerInstance();
        }
    }

    // The Confluent producer starts the thread that invokes the delivery handlers, which must not inherit the async context of the caller
    // (e.g. the produce activity, when the producer is recreated while producing after a fatal error), or the logs and the activities of
    // the delivery reports of all the following messages would be correlated with it
    private ConfluentProducerInstance CreateConfluentProducerInstance()
    {
        using (ExecutionContext.SuppressFlow())
        {
            return new ConfluentProducerInstance(_producerBuilder.Build(), Configuration.AreDeliveryReportsEnabled);
        }
    }

    private void DisposeFailedConfluentProducer(IProducer<byte[]?, byte[]?> confluentProducer)
    {
        ConfluentProducerInstance? confluentProducerInstance;

        lock (_confluentProducerLock)
        {
            confluentProducerInstance = _confluentProducerInstance;

            // Another call already disposed this instance and possibly recreated the producer
            if (confluentProducerInstance == null || confluentProducerInstance.ConfluentProducer != confluentProducer)
                return;

            _confluentProducerInstance = null;
            _transactionsInitializedProducer = null;
        }

        // Not flushed, since the producer is unusable after a fatal error
        confluentProducerInstance.DisposeAndFailPendingDeliveries();
    }

    private void InitTransactionsCore(IProducer<byte[]?, byte[]?> confluentProducer)
    {
        if (_transactionsInitializedProducer == confluentProducer)
            return;

        confluentProducer.InitTransactions(Configuration.TransactionsInitTimeout);
        _logger.LogTransactionsInitialized(this);
        _transactionsInitializedProducer = confluentProducer;
    }

    // Tracks the deliveries pending in a Confluent producer instance, to fail them once it's disposed: no delivery report is received
    // after the disposal, so the produce operations and callbacks still pending would otherwise never complete
    internal sealed class ConfluentProducerInstance
    {
        private readonly System.Threading.Lock _pendingDeliveriesLock = new();

        private readonly HashSet<IPendingDelivery> _pendingDeliveries = new(ReferenceEqualityComparer.Instance);

        private readonly bool _areDeliveryReportsEnabled;

        private bool _isDisposed;

        public ConfluentProducerInstance(IProducer<byte[]?, byte[]?> confluentProducer, bool areDeliveryReportsEnabled)
        {
            ConfluentProducer = confluentProducer;
            _areDeliveryReportsEnabled = areDeliveryReportsEnabled;
        }

        public IProducer<byte[]?, byte[]?> ConfluentProducer { get; }

        public void Produce(
            TopicPartition topicPartition,
            Message<byte[]?, byte[]?> message,
            Action<DeliveryReport<byte[]?, byte[]?>> deliveryHandler)
        {
            if (!_areDeliveryReportsEnabled)
            {
                ProduceWithoutDeliveryReport(topicPartition, message, deliveryHandler);
                return;
            }

            PendingProduce pendingDelivery = new(this, topicPartition, message.Key, deliveryHandler);
            ProduceCore(topicPartition, message, pendingDelivery, pendingDelivery.OnDeliveryReport);
        }

        public Task<DeliveryResult<byte[]?, byte[]?>> ProduceAsync(
            TopicPartition topicPartition,
            Message<byte[]?, byte[]?> message,
            CancellationToken cancellationToken)
        {
            // Nothing is pending without the delivery reports, since the message is only enqueued
            if (!_areDeliveryReportsEnabled)
                return ConfluentProducer.ProduceAsync(topicPartition, message, cancellationToken);

            // Built on Produce, since the task of the Confluent.Kafka ProduceAsync completes asynchronously after the delivery report,
            // possibly after the flush returned and the producer was disposed, and the delivered message would be failed
            PendingProduceAsync pendingDelivery = new(this, topicPartition, message.Key, cancellationToken);
            ProduceCore(topicPartition, message, pendingDelivery, pendingDelivery.OnDeliveryReport);
            return pendingDelivery.Task;
        }

        public int DisposeAndFailPendingDeliveries()
        {
            int failedDeliveriesCount;

            try
            {
                ConfluentProducer.Dispose();
            }
            finally
            {
                failedDeliveriesCount = FailPendingDeliveries();
            }

            return failedDeliveriesCount;
        }

        public void Unregister(IPendingDelivery pendingDelivery)
        {
            lock (_pendingDeliveriesLock)
            {
                _pendingDeliveries.Remove(pendingDelivery);
            }
        }

        // Without the delivery reports Confluent.Kafka rejects a delivery handler: the message is only enqueued and reported right away,
        // as in the Confluent.Kafka ProduceAsync
        [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Like the Confluent.Kafka poll thread")]
        private void ProduceWithoutDeliveryReport(
            TopicPartition topicPartition,
            Message<byte[]?, byte[]?> message,
            Action<DeliveryReport<byte[]?, byte[]?>> deliveryHandler)
        {
            ConfluentProducer.Produce(topicPartition, message);

            try
            {
                deliveryHandler.Invoke(
                    new DeliveryReport<byte[]?, byte[]?>
                    {
                        Error = new Error(ErrorCode.NoError),
                        Status = PersistenceStatus.NotPersisted,
                        Message = message,
                        TopicPartitionOffset = new TopicPartitionOffset(topicPartition, Offset.Unset)
                    });
            }
            catch (Exception)
            {
                // Ignored, since the message is already produced and the caller mustn't retry it
            }
        }

        private void ProduceCore(
            TopicPartition topicPartition,
            Message<byte[]?, byte[]?> message,
            IPendingDelivery pendingDelivery,
            Action<DeliveryReport<byte[]?, byte[]?>> deliveryHandler)
        {
            // Registered before producing, since the delivery report can be received before Produce returns
            bool isRegistered = TryRegister(pendingDelivery);

            try
            {
                ConfluentProducer.Produce(topicPartition, message, deliveryHandler);
            }
            catch (Exception)
            {
                // A concurrent disposal might have already failed the delivery, which is then the only outcome
                if (pendingDelivery.TryComplete())
                    throw;

                return;
            }

            if (!isRegistered)
                pendingDelivery.Fail();
        }

        private bool TryRegister(IPendingDelivery pendingDelivery)
        {
            lock (_pendingDeliveriesLock)
            {
                if (_isDisposed)
                    return false;

                _pendingDeliveries.Add(pendingDelivery);
                return true;
            }
        }

        private int FailPendingDeliveries()
        {
            IPendingDelivery[] pendingDeliveries;

            // The deliveries registered from now on are failed by the producing thread
            lock (_pendingDeliveriesLock)
            {
                _isDisposed = true;
                pendingDeliveries = [.. _pendingDeliveries];
                _pendingDeliveries.Clear();
            }

            return pendingDeliveries.Count(pendingDelivery => pendingDelivery.Fail());
        }
    }

    // The delivery is completed only once, either by its delivery report or by the failure after the disposal of the producer
    internal sealed class PendingProduce : IPendingDelivery
    {
        private readonly ConfluentProducerInstance _confluentProducerInstance;

        private readonly TopicPartition _topicPartition;

        private readonly byte[]? _key;

        private readonly Action<DeliveryReport<byte[]?, byte[]?>> _deliveryHandler;

        private int _isCompleted;

        public PendingProduce(
            ConfluentProducerInstance confluentProducerInstance,
            TopicPartition topicPartition,
            byte[]? key,
            Action<DeliveryReport<byte[]?, byte[]?>> deliveryHandler)
        {
            _confluentProducerInstance = confluentProducerInstance;
            _topicPartition = topicPartition;
            _key = key;
            _deliveryHandler = deliveryHandler;
        }

        public void OnDeliveryReport(DeliveryReport<byte[]?, byte[]?> deliveryReport)
        {
            if (TryComplete())
                _deliveryHandler.Invoke(deliveryReport);
        }

        public bool Fail()
        {
            if (!TryComplete())
                return false;

            // The handler is invoked in the thread pool rather than in the disposing thread, as the reports are in the poll thread
            ThreadPool.UnsafeQueueUserWorkItem(static pendingDelivery => pendingDelivery.InvokeHandlerWithFailure(), this, false);
            return true;
        }

        public bool TryComplete()
        {
            if (Interlocked.Exchange(ref _isCompleted, 1) != 0)
                return false;

            _confluentProducerInstance.Unregister(this);
            return true;
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Must not crash the thread pool")]
        private void InvokeHandlerWithFailure()
        {
            try
            {
                _deliveryHandler.Invoke(
                    new DeliveryReport<byte[]?, byte[]?>
                    {
                        Error = CreateProducerDisposedError(),
                        Status = PersistenceStatus.PossiblyPersisted,
                        Message = new Message<byte[]?, byte[]?> { Key = _key },
                        TopicPartitionOffset = new TopicPartitionOffset(_topicPartition, Offset.Unset)
                    });
            }
            catch (Exception)
            {
                // Ignored like in the Confluent.Kafka poll thread (the KafkaProducer handler catches its exceptions anyway)
            }
        }
    }

    // The delivery is completed only once, either by its delivery report or by the failure after the disposal of the producer, while the
    // cancellation only cancels the task, as in the Confluent.Kafka ProduceAsync: the message is still produced and its delivery pending
    internal sealed class PendingProduceAsync : TaskCompletionSource<DeliveryResult<byte[]?, byte[]?>>, IPendingDelivery
    {
        private readonly ConfluentProducerInstance _confluentProducerInstance;

        private readonly TopicPartition _topicPartition;

        private readonly byte[]? _key;

        private readonly CancellationTokenRegistration _cancellationTokenRegistration;

        private int _isCompleted;

        public PendingProduceAsync(
            ConfluentProducerInstance confluentProducerInstance,
            TopicPartition topicPartition,
            byte[]? key,
            CancellationToken cancellationToken)
            : base(TaskCreationOptions.RunContinuationsAsynchronously) // The continuations mustn't run in the poll thread
        {
            _confluentProducerInstance = confluentProducerInstance;
            _topicPartition = topicPartition;
            _key = key;

            // Registered before the delivery is shared with the threads that complete it and unregister the cancellation
            _cancellationTokenRegistration = cancellationToken.UnsafeRegister(
                static (pendingDelivery, token) => ((PendingProduceAsync)pendingDelivery!).TrySetCanceled(token),
                this);
        }

        public void OnDeliveryReport(DeliveryReport<byte[]?, byte[]?> deliveryReport)
        {
            if (!TryComplete())
                return;

            if (deliveryReport.Error is { IsError: true })
                TrySetException(new ProduceException<byte[]?, byte[]?>(deliveryReport.Error, deliveryReport));
            else
                TrySetResult(deliveryReport);
        }

        public bool Fail()
        {
            if (!TryComplete())
                return false;

            TrySetException(
                new ProduceException<byte[]?, byte[]?>(
                    CreateProducerDisposedError(),
                    new DeliveryResult<byte[]?, byte[]?>
                    {
                        Status = PersistenceStatus.PossiblyPersisted,
                        Message = new Message<byte[]?, byte[]?> { Key = _key },
                        TopicPartitionOffset = new TopicPartitionOffset(_topicPartition, Offset.Unset)
                    }));
            return true;
        }

        public bool TryComplete()
        {
            if (Interlocked.Exchange(ref _isCompleted, 1) != 0)
                return false;

            _confluentProducerInstance.Unregister(this);
            _cancellationTokenRegistration.Unregister();
            return true;
        }
    }
}
