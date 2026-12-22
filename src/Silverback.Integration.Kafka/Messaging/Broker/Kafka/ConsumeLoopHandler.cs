// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

internal sealed class ConsumeLoopHandler : IDisposable
{
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly KafkaConsumer _consumer;

    private readonly ISilverbackLogger _logger;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly ConsumerChannelsManager _channelsManager;

    private readonly OffsetsTracker _offsetsTracker;

    private readonly System.Threading.Lock _lock = new(); // serializes the loop start and stop

    private CancellationTokenSource _cancellationTokenSource = new();

    private TaskCompletionSource<bool>? _consumeTaskCompletionSource;

    private TaskCompletionSource<bool>? _pendingPollTaskCompletionSource;

    private DateTime _lastSuccessfulConsume = DateTime.UtcNow;

    private bool _isDisposed;

    public ConsumeLoopHandler(
        KafkaConsumer consumer,
        ConsumerChannelsManager channelsManager,
        OffsetsTracker offsetsTracker,
        ISilverbackLogger logger)
    {
        _consumer = Check.NotNull(consumer);
        _channelsManager = Check.NotNull(channelsManager);
        _offsetsTracker = Check.NotNull(offsetsTracker);
        _logger = Check.NotNull(logger);
    }

    public string Id { get; } = Guid.NewGuid().ToString();

    public Task Stopping => _consumeTaskCompletionSource?.Task ?? Task.CompletedTask;

    public bool IsConsuming { get; private set; }

    public void Start()
    {
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        Task previousLoop;
        TaskCompletionSource<bool> taskCompletionSource = new();
        CancellationToken cancellationToken;
        CancellationToken processingToken = _consumer.RequestHandler.ProcessingToken;

        lock (_lock)
        {
            if (IsConsuming)
                return;

            IsConsuming = true;

            // The canceled source is disposed by the stop that canceled it, since its callbacks may still be running
            if (_cancellationTokenSource.IsCancellationRequested)
                _cancellationTokenSource = new CancellationTokenSource();

            // A previous loop may still be inside Consume after a non-blocking stop, so the new loop must wait for it to exit
            previousLoop = Stopping;
            _consumeTaskCompletionSource = taskCompletionSource;
            cancellationToken = _cancellationTokenSource.Token;
        }

        // The loop outlives the caller, which may be processing a message (even of another consumer): it must not inherit its async
        // context, including the current activity and channel incarnation
        using (ExecutionContext.SuppressFlow())
        {
            Task.Factory.StartNew(
                    () => ConsumeUntilStopped(previousLoop, taskCompletionSource, processingToken, cancellationToken),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default)
                .FireAndForget();
        }
    }

    public async Task StopAsync()
    {
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        CancellationTokenSource? canceledTokenSource = null;
        Task cancellation = Task.CompletedTask;
        Task stopping;

        lock (_lock)
        {
            stopping = Stopping;

            // Flag the loop as stopped as soon as it is canceled, without waiting for the cancellation callbacks (e.g. of a write
            // waiting for room in a full channel): a start following a non-blocking stop must create a new loop
            if (IsConsuming)
            {
                IsConsuming = false;
                canceledTokenSource = _cancellationTokenSource;
                cancellation = canceledTokenSource.CancelAsync();
            }
        }

        if (canceledTokenSource != null)
        {
            _logger.LogConsumeLoopHandlerStopping(_consumer, Id);

            await cancellation.ConfigureAwait(false);
            canceledTokenSource.Dispose();

            _logger.LogConsumeLoopHandlerAwaitingStoppingToken(_consumer, Id);
        }

        await stopping.ConfigureAwait(false);
    }

    public Task WaitUntilCurrentPollCompletesAsync()
    {
        Task stopping = Stopping;

        if (stopping.IsCompleted)
            return Task.CompletedTask;

        // Joins the wait already pending, if any. The only caller serializes the calls under the assignment lock, but the exchange keeps
        // the method safe without it.
        TaskCompletionSource<bool> newCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> completion =
            Interlocked.CompareExchange(ref _pendingPollTaskCompletionSource, newCompletion, null) ?? newCompletion;

        // Stopping also completes the wait if the last poll finished before this request was registered
        return Task.WhenAny(completion.Task, stopping);
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _logger.LogConsumeLoopHandlerDisposing(_consumer, Id);

        StopAsync().SafeWait();
        _cancellationTokenSource.Dispose();

        _logger.LogConsumeLoopHandlerDisposed(_consumer, Id);

        _isDisposed = true;
    }

    // The processing token is canceled as soon as a stop or a reconnection is requested, when the client can't be polled anymore, while the
    // loop is canceled later
    private static bool IsStopping(CancellationToken processingToken, CancellationToken cancellationToken) =>
        processingToken.IsCancellationRequested || cancellationToken.IsCancellationRequested;

    private void ConsumeUntilStopped(
        Task previousLoop,
        TaskCompletionSource<bool> taskCompletionSource,
        CancellationToken processingToken,
        CancellationToken cancellationToken)
    {
        // Wait synchronously to keep polling on this long-running thread; the Confluent consumer must not be polled concurrently
        if (!previousLoop.IsCompleted)
            previousLoop.SafeWait();

        _logger.LogConsumeLoopStarting(_consumer, Id, taskCompletionSource.Task.Id);

        // Reset the last successful consume time to avoid false stall detection
        _lastSuccessfulConsume = DateTime.UtcNow;

        // Before polling: read again the partitions whose reader was stopped by the last poll of the previous loop, seek back to consume the
        // records discarded by the stop again, then resume the partitions paused by a rollback that the stop defeated
        bool continueConsuming = RestorePartitions(processingToken, cancellationToken);

        while (continueConsuming && !IsStopping(processingToken, cancellationToken))
        {
            continueConsuming = ConsumeOnce(processingToken, cancellationToken);
            NotifyPollCompleted();
        }

        _logger.LogConsumeLoopStopped(_consumer, Id, taskCompletionSource.Task.Id);

        taskCompletionSource.TrySetResult(true);
        NotifyPollCompleted();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private bool ConsumeOnce(CancellationToken processingToken, CancellationToken cancellationToken)
    {
        try
        {
            ConsumeResult<byte[]?, byte[]?>? consumeResult = Consume(_consumer.Client, processingToken, cancellationToken);

            if (consumeResult == null)
                return CheckConsumerStall(processingToken);

            _lastSuccessfulConsume = DateTime.UtcNow;
            _logger.LogConsuming(consumeResult, _consumer);

            // The end of partition is a position, not a record to be consumed again after a restart
            if (consumeResult.IsPartitionEOF)
            {
                _consumer.OnEndOfPartitionPolled(consumeResult.TopicPartition);
            }
            else
            {
                _offsetsTracker.TrackOffset(consumeResult.TopicPartitionOffset);
                _consumer.OnRecordPolled(consumeResult.TopicPartitionOffset);
            }

            _channelsManager.Write(consumeResult, cancellationToken);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogConsumingCanceled(_consumer, ex);
        }
        catch (ChannelClosedException ex)
        {
            // The channel can be closed while a concurrent rollback or rebalance retires it
            _logger.LogConsumingCanceled(_consumer, ex);
        }
        catch (Exception ex)
        {
            HandleFailure(ex, processingToken, cancellationToken);
            return false;
        }

        return true;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private bool RestorePartitions(CancellationToken processingToken, CancellationToken cancellationToken)
    {
        if (IsStopping(processingToken, cancellationToken))
            return true;

        try
        {
            _consumer.StartReadingAssignment();
            _consumer.SeekToUncommittedOffsets();
            _consumer.ResumeRollbackPausedPartitions();
            return true;
        }
        catch (Exception ex)
        {
            // Handled like a failing poll
            if (IsStopping(processingToken, cancellationToken))
            {
                _logger.LogConsumingCanceled(_consumer, ex);
                return true;
            }

            HandleFailure(ex, processingToken, cancellationToken);
            return false;
        }
    }

    // Two loops overlapping on a stop and a start can notify concurrently: the exchange completes the pending wait only once
    private void NotifyPollCompleted() => Interlocked.Exchange(ref _pendingPollTaskCompletionSource, null)?.TrySetResult(true);

    [SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Temporary tracing")]
    private ConsumeResult<byte[]?, byte[]?>? Consume(
        IConfluentConsumerWrapper client,
        CancellationToken processingToken,
        CancellationToken cancellationToken)
    {
        try
        {
            return client.Consume(_consumer.Configuration.PollingTimeout);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Ignore exceptions if the client is being disconnected
            processingToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private bool CheckConsumerStall(CancellationToken processingToken)
    {
        if (_consumer.Configuration.StallDetectionThreshold is not { } stallDetectionThreshold ||
            DateTime.UtcNow - _lastSuccessfulConsume <= stallDetectionThreshold)
        {
            return true;
        }

        _logger.LogStaleConsumer(stallDetectionThreshold, _consumer);
        _consumer.RequestHandler.RequestReconnect(processingToken);

        return false;
    }

    private void HandleFailure(Exception ex, CancellationToken processingToken, CancellationToken cancellationToken)
    {
        if (_consumer.Configuration.EnableAutoRecovery)
        {
            _logger.LogKafkaExceptionAutoRecovery(_consumer, ex);
            _consumer.RequestHandler.RequestReconnect(processingToken);
            return;
        }

        _logger.LogKafkaExceptionNoAutoRecovery(_consumer, ex);

        // The exceptions thrown while stopping can be caused by the stop itself
        if (!IsStopping(processingToken, cancellationToken))
            _consumer.RequestHandler.RequestStop(null, processingToken);
    }
}
