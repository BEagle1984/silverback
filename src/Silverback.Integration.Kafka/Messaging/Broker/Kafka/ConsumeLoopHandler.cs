// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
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

    private readonly System.Threading.Lock _lock = new(); // serializes the loop start and stop

    private CancellationTokenSource _cancellationTokenSource = new();

    private TaskCompletionSource<bool>? _consumeTaskCompletionSource;

    private DateTime _lastSuccessfulConsume = DateTime.UtcNow;

    private bool _isDisposed;

    public ConsumeLoopHandler(KafkaConsumer consumer, ISilverbackLogger logger)
    {
        _consumer = Check.NotNull(consumer);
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

            // Flag the loop as stopped as soon as it is canceled, without waiting for the cancellation callbacks: a start following a
            // non-blocking stop must create a new loop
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

        bool continueConsuming = StartReadingAssignment(processingToken, cancellationToken);

        while (continueConsuming && !IsStopping(processingToken, cancellationToken))
        {
            continueConsuming = ConsumeOnce(processingToken, cancellationToken);
        }

        _logger.LogConsumeLoopStopped(_consumer, Id, taskCompletionSource.Task.Id);

        taskCompletionSource.TrySetResult(true);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private bool ConsumeOnce(CancellationToken processingToken, CancellationToken cancellationToken)
    {
        try
        {
            ConsumeResult<byte[]?, byte[]?>? consumeResult =
                _consumer.PrepareToPoll() ?? Consume(_consumer.Client, processingToken, cancellationToken);

            if (consumeResult == null)
                return CheckConsumerStall(processingToken);

            _lastSuccessfulConsume = DateTime.UtcNow;
            _logger.LogConsuming(consumeResult, _consumer);

            _consumer.DispatchPolledResult(consumeResult);
        }
        catch (OperationCanceledException ex)
        {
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
    private bool StartReadingAssignment(CancellationToken processingToken, CancellationToken cancellationToken)
    {
        if (IsStopping(processingToken, cancellationToken))
            return true;

        try
        {
            _consumer.StartReadingAssignment();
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
