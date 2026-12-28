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
        CancellationToken processingToken = _consumer.RequestHandler.ProcessingToken;

        lock (_lock)
        {
            if (IsConsuming)
                return;

            IsConsuming = true;

            // A previous loop may still be inside Consume after a non-blocking stop, so the new loop must wait for it to exit
            previousLoop = Stopping;
            _consumeTaskCompletionSource = taskCompletionSource;
        }

        // The loop outlives the caller, which may be processing a message (even of another consumer): it must not inherit its async
        // context, including the current activity and channel incarnation
        using (ExecutionContext.SuppressFlow())
        {
            Task.Factory.StartNew(
                    () => ConsumeUntilStopped(previousLoop, taskCompletionSource, processingToken),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default)
                .FireAndForget();
        }
    }

    /// <summary>
    ///     Stops the loop, canceling the processing token of the consumer. A later start creates a new loop, even if this one didn't exit yet.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> that completes when the loop exits.
    /// </returns>
    public Task StopAsync()
    {
        bool wasConsuming;
        Task stopping;

        lock (_lock)
        {
            stopping = Stopping;
            wasConsuming = IsConsuming;
            IsConsuming = false;
        }

        if (wasConsuming)
            _logger.LogConsumeLoopHandlerStopping(_consumer, Id);

        // Even if the caller cancels it as well: a loop started while the consumer is being disposed would never exit
        _consumer.CancelProcessingToken();

        return stopping;
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _logger.LogConsumeLoopHandlerDisposing(_consumer, Id);

        StopAsync().SafeWait();

        _logger.LogConsumeLoopHandlerDisposed(_consumer, Id);

        _isDisposed = true;
    }

    private void ConsumeUntilStopped(
        Task previousLoop,
        TaskCompletionSource<bool> taskCompletionSource,
        CancellationToken processingToken)
    {
        // Wait synchronously to keep polling on this long-running thread; the Confluent consumer must not be polled concurrently
        if (!previousLoop.IsCompleted)
            previousLoop.SafeWait();

        _logger.LogConsumeLoopStarting(_consumer, Id, taskCompletionSource.Task.Id);

        // Reset the last successful consume time to avoid false stall detection
        _lastSuccessfulConsume = DateTime.UtcNow;

        bool continueConsuming = StartReadingAssignment(processingToken);

        while (continueConsuming && !processingToken.IsCancellationRequested)
        {
            continueConsuming = ConsumeOnce(processingToken);
        }

        _logger.LogConsumeLoopStopped(_consumer, Id, taskCompletionSource.Task.Id);

        taskCompletionSource.TrySetResult(true);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private bool ConsumeOnce(CancellationToken processingToken)
    {
        try
        {
            ConsumeResult<byte[]?, byte[]?>? consumeResult = _consumer.PrepareToPoll() ?? Consume(_consumer.Client, processingToken);

            if (consumeResult == null)
                return CheckConsumerStall(processingToken);

            _lastSuccessfulConsume = DateTime.UtcNow;
            _logger.LogConsuming(consumeResult, _consumer);

            _consumer.DispatchPolledResult(consumeResult);
        }
        catch (OperationCanceledException ex) when (processingToken.IsCancellationRequested)
        {
            _logger.LogConsumingCanceled(_consumer, ex);
        }
        catch (Exception ex)
        {
            _consumer.HandleFailure(ex, processingToken);
            return false;
        }

        return true;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private bool StartReadingAssignment(CancellationToken processingToken)
    {
        if (processingToken.IsCancellationRequested)
            return true;

        try
        {
            _consumer.StartReadingAssignment();
            return true;
        }
        catch (Exception ex)
        {
            // Handled like a failing poll
            if (processingToken.IsCancellationRequested)
            {
                _logger.LogConsumingCanceled(_consumer, ex);
                return true;
            }

            _consumer.HandleFailure(ex, processingToken);
            return false;
        }
    }

    [SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Temporary tracing")]
    private ConsumeResult<byte[]?, byte[]?>? Consume(IConfluentConsumerWrapper client, CancellationToken processingToken)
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
}
