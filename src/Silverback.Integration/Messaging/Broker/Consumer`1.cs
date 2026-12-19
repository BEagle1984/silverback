// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <inheritdoc cref="IConsumer" />
/// <typeparam name="TIdentifier">
///     The type of the <see cref="IBrokerMessageIdentifier" /> used by the consumer implementation.
/// </typeparam>
public abstract class Consumer<TIdentifier> : IConsumer, IStopOnFailureConsumer, IDisposable
    where TIdentifier : class, IBrokerMessageIdentifier
{
    private readonly IReadOnlyList<IConsumerBehavior> _behaviors;

    private readonly ISilverbackLogger<IConsumer> _logger;

    private readonly ConsumerStatusInfo _statusInfo;

    private readonly ConcurrentDictionary<IBrokerMessageIdentifier, int> _failedAttemptsDictionary = new();

    private readonly SemaphoreSlim _startStopSemaphore = new(1);

    private CancellationTokenSource _processingCancellationTokenSource = new();

    private int _startGeneration;

    // The start and stop flags are updated under the start/stop semaphore but read from any thread (e.g. by the consume loop and the
    // broker callbacks). They are volatile and IsStartedAndNotStopping reads them in the reverse order of their updates (the start
    // sets IsStarted before resetting IsStarting, the stop resets IsStarted before IsStopping): a starting consumer is never seen
    // as stopped, nor a stopped consumer as started.
    private volatile bool _isStarting;

    private volatile bool _isStarted;

    private volatile bool _isStopping;

    // 1 while a reconnect is in progress, set and reset via Interlocked
    private int _isReconnecting;

    private bool _isDisposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="Consumer{TIdentifier}" /> class.
    /// </summary>
    /// <param name="name">
    ///     The consumer name. Must not be empty.
    /// </param>
    /// <param name="client">
    ///     The <see cref="IBrokerClient" />.
    /// </param>
    /// <param name="endpointsConfiguration">
    ///     The endpoints' configuration.
    /// </param>
    /// <param name="behaviorsProvider">
    ///     The <see cref="IBrokerBehaviorsProvider{TBehavior}" />.
    /// </param>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" /> to be used to resolve the necessary services.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    protected Consumer(
        string name,
        IBrokerClient client,
        IReadOnlyCollection<ConsumerEndpointConfiguration> endpointsConfiguration,
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider,
        IServiceProvider serviceProvider,
        ISilverbackLogger<IConsumer> logger)
    {
        Name = Check.NotNullOrEmpty(name);
        Client = Check.NotNull(client);
        EndpointsConfiguration = Check.NotNull(endpointsConfiguration);
        _behaviors = Check.NotNull(behaviorsProvider).GetBehaviorsList();
        ServiceProvider = Check.NotNull(serviceProvider);
        _statusInfo = new ConsumerStatusInfo(serviceProvider.GetRequiredService<TimeProvider>());
        _logger = Check.NotNull(logger);

        Client.Initialized.AddHandler(OnClientConnectedAsync);
        Client.Disconnecting.AddHandler(OnClientDisconnectingAsync);
    }

    /// <inheritdoc cref="IConsumer.Name" />
    public string Name { get; }

    /// <inheritdoc cref="IConsumer.DisplayName" />
    /// <remarks>
    ///     The <see cref="DisplayName" /> is currently returning the <see cref="Name" /> but this might change in future implementations.
    /// </remarks>
    public string DisplayName => Name;

    /// <inheritdoc cref="IConsumer.Client" />
    public IBrokerClient Client { get; }

    /// <inheritdoc cref="IConsumer.EndpointsConfiguration" />
    public IReadOnlyCollection<ConsumerEndpointConfiguration> EndpointsConfiguration { get; }

    /// <inheritdoc cref="IConsumer.StatusInfo" />
    public IConsumerStatusInfo StatusInfo => _statusInfo;

    /// <summary>
    ///     Gets a value indicating whether the processing was canceled by stopping the consumer and the consumer wasn't restarted
    ///     since.
    /// </summary>
    internal bool IsProcessingCanceled => _processingCancellationTokenSource.IsCancellationRequested;

    /// <summary>
    ///     Gets the <see cref="IServiceProvider" /> to be used to resolve the necessary services.
    /// </summary>
    protected IServiceProvider ServiceProvider { get; }

    /// <summary>
    ///     Gets a value indicating whether the consumer is starting (or connecting to start).
    /// </summary>
    protected bool IsStarting
    {
        get => _isStarting;
        private set => _isStarting = value;
    }

    /// <summary>
    ///     Gets a value indicating whether the consumer is started.
    /// </summary>
    protected bool IsStarted
    {
        get => _isStarted;
        private set => _isStarted = value;
    }

    /// <summary>
    ///     Gets a value indicating whether the consumer is being stopped.
    /// </summary>
    protected bool IsStopping
    {
        get => _isStopping;
        private set => _isStopping = value;
    }

    /// <inheritdoc cref="IConsumer.TriggerReconnectAsync" />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    public async ValueTask TriggerReconnectAsync()
    {
        if (_isDisposed || Interlocked.CompareExchange(ref _isReconnecting, 1, 0) != 0)
            return;

        _logger.LogConsumerReconnectTriggered(this);

        // Await stopping but disconnect/reconnect in a separate thread to avoid deadlocks. Reconnecting restarts the consumer: a
        // consumer that is stopped or being stopped (e.g. by StopAsync) is left stopped.
        bool isStopped;

        try
        {
            isStopped = await StopCoreAsync(null, waitUntilStopped: false, ignoreOnceCanceled: true).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The failed stop leaves the consumer started: a later request must still be able to reconnect it
            Interlocked.Exchange(ref _isReconnecting, 0);
            throw;
        }

        if (!isStopped)
        {
            Interlocked.Exchange(ref _isReconnecting, 0);
            _logger.LogConsumerReconnectIgnored(this);
            return;
        }

        // The reconnect outlives the caller, which may be processing the consumed message (e.g. the error policies): it must not
        // inherit its async context, or its activity and the objects stored in its SilverbackContext would leak into the reconnected
        // client
        using (ExecutionContext.SuppressFlow())
        {
            Task.Run(async () =>
                {
                    try
                    {
                        await WaitUntilConsumingStoppedAsync().ConfigureAwait(false);
                        await Client.ReconnectAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _isReconnecting, 0);
                    }
                })
                .FireAndForget();
        }
    }

    /// <inheritdoc cref="IConsumer.StartAsync" />
    public async ValueTask StartAsync()
    {
        await _startStopSemaphore.WaitAsync().ConfigureAwait(false);

        if (IsStarted)
        {
            _startStopSemaphore.Release();
            return;
        }

        // Set before reading the status, with a full fence between the write and the read: the disconnect changes the status and then
        // reads IsStarting, so at least one of the two sides must see the other and a pending start is never missed
        IsStarting = true;
        Interlocked.MemoryBarrier();

        if (Client.Status is not (ClientStatus.Initialized or ClientStatus.Initializing))
        {
            IsStarting = false;
            _startStopSemaphore.Release();
            throw new InvalidOperationException("The underlying client is not connected.");
        }

        _logger.LogConsumerStarting(this);

        try
        {
            if (_processingCancellationTokenSource.IsCancellationRequested)
            {
                _processingCancellationTokenSource.Dispose();
                _processingCancellationTokenSource = new CancellationTokenSource();
            }

            Interlocked.Increment(ref _startGeneration);

            await StartCoreAsync().ConfigureAwait(false);

            // Set before resetting IsStarting, as IsStartedAndNotStopping requires
            IsStarted = true;

            _logger.LogConsumerStarted(this);
        }
        catch (Exception ex)
        {
            _logger.LogConsumerStartError(this, ex);
            throw;
        }
        finally
        {
            IsStarting = false;
            _startStopSemaphore.Release();
        }
    }

    /// <inheritdoc cref="IConsumer.StopAsync(bool)" />
    public async ValueTask StopAsync(bool waitUntilStopped = true) =>
        await StopCoreAsync(null, waitUntilStopped, ignoreOnceCanceled: false).ConfigureAwait(false);

    /// <inheritdoc cref="IConsumer.StopAsync(IBrokerMessageIdentifier, bool)" />
    public async ValueTask StopAsync(IBrokerMessageIdentifier brokerMessageIdentifier, bool waitUntilStopped = true)
    {
        Check.NotNull(brokerMessageIdentifier);

        await StopCoreAsync((TIdentifier)brokerMessageIdentifier, waitUntilStopped, ignoreOnceCanceled: true).ConfigureAwait(false);
    }

    /// <inheritdoc cref="IStopOnFailureConsumer.TryStopOnFailureAsync" />
    async ValueTask<int?> IStopOnFailureConsumer.TryStopOnFailureAsync(
        IBrokerMessageIdentifier brokerMessageIdentifier,
        CancellationToken processingCancellationToken)
    {
        Check.NotNull(brokerMessageIdentifier);

        // Read before requesting the stop. The stop is accepted only if the processing token isn't canceled (checked by StopCoreAsync under
        // the start/stop semaphore): the consumer wasn't stopped, and therefore not restarted, since the processing started, so the
        // generation read here is still current
        int startGeneration = _startGeneration;

        bool isStopped = await StopCoreAsync(
                (TIdentifier)brokerMessageIdentifier,
                waitUntilStopped: false,
                ignoreOnceCanceled: true,
                processingCancellationToken)
            .ConfigureAwait(false);

        return isStopped ? startGeneration : null;
    }

    /// <inheritdoc cref="IStopOnFailureConsumer.DisconnectAfterStopOnFailureAsync" />
    async ValueTask IStopOnFailureConsumer.DisconnectAfterStopOnFailureAsync(int startGeneration)
    {
        // Restarted after the stop (and possibly stopped again). The consumer can still be restarted before the disconnection begins, as
        // when the exception reaches the reader.
        if (_startGeneration != startGeneration)
            return;

        await Client.DisconnectAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="IConsumer.CommitAsync(IBrokerMessageIdentifier)" />
    public ValueTask CommitAsync(IBrokerMessageIdentifier brokerMessageIdentifier)
    {
        Check.NotNull(brokerMessageIdentifier);

        return CommitAsync([brokerMessageIdentifier]);
    }

    /// <inheritdoc cref="IConsumer.CommitAsync(IReadOnlyCollection{IBrokerMessageIdentifier})" />
    public async ValueTask CommitAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers)
    {
        Check.NotNull(brokerMessageIdentifiers);

        try
        {
            await CommitCoreAsync([.. brokerMessageIdentifiers.Cast<TIdentifier>()]).ConfigureAwait(false);

            if (_failedAttemptsDictionary.IsEmpty)
                return;

            foreach (IBrokerMessageIdentifier messageIdentifier in brokerMessageIdentifiers)
            {
                _failedAttemptsDictionary.TryRemove(messageIdentifier, out _);
            }
        }
        catch (Exception ex)
        {
            _logger.LogConsumerCommitError(this, brokerMessageIdentifiers, ex);
            throw;
        }
    }

    /// <inheritdoc cref="IConsumer.RollbackAsync(IBrokerMessageIdentifier)" />
    public ValueTask RollbackAsync(IBrokerMessageIdentifier brokerMessageIdentifier)
    {
        Check.NotNull(brokerMessageIdentifier);

        return RollbackAsync([brokerMessageIdentifier]);
    }

    /// <inheritdoc cref="IConsumer.RollbackAsync(IReadOnlyCollection{IBrokerMessageIdentifier})" />
    public async ValueTask RollbackAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers)
    {
        Check.NotNull(brokerMessageIdentifiers);

        try
        {
            await RollbackCoreAsync([.. brokerMessageIdentifiers.Cast<TIdentifier>()]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogConsumerRollbackError(this, brokerMessageIdentifiers, ex);
            throw;
        }
    }

    /// <inheritdoc cref="IConsumer.IncrementFailedAttempts" />
    public int IncrementFailedAttempts(IInboundEnvelope envelope)
    {
        Check.NotNull(envelope);

        return _failedAttemptsDictionary.AddOrUpdate(
            envelope.BrokerMessageIdentifier,
            _ => envelope.Headers.GetValueOrDefault<int>(DefaultMessageHeaders.FailedAttempts) + 1,
            (_, count) => count + 1);
    }

    /// <inheritdoc cref="IDisposable.Dispose" />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Starts consuming. Called to resume consuming after <see cref="StopAsync(bool)" /> has been called.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask StartCoreAsync();

    /// <summary>
    ///     Checks whether consuming should stop and marks the consumer as stopping.
    /// </summary>
    /// <remarks>
    ///     Called after acquiring the start/stop semaphore, before canceling processing. Overrides must keep any
    ///     broker-specific validation atomic with the call to the base implementation that marks the consumer as stopping.
    /// </remarks>
    /// <param name="brokerMessageIdentifier">
    ///     The original identifier from the message that caused the stop request, or <c>null</c> for an unconditional stop.
    /// </param>
    /// <returns>A value indicating whether the stop request was accepted.</returns>
    protected virtual bool TryBeginStop(TIdentifier? brokerMessageIdentifier)
    {
        if (!IsStarted)
            return false;

        IsStopping = true;

        return true;
    }

    /// <summary>
    ///     Stops consuming while staying connected to the message broker.
    /// </summary>
    /// <remarks>
    ///     Called before the processing is canceled, so that no further message is read when the subscribers react to the
    ///     cancellation. It must therefore not wait for the pending processing to complete.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask StopCoreAsync();

    /// <summary>
    ///     Commits the specified messages sending the acknowledgement to the message broker.
    /// </summary>
    /// <param name="brokerMessageIdentifiers">
    ///     The identifiers of to message be committed.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask CommitCoreAsync(IReadOnlyCollection<TIdentifier> brokerMessageIdentifiers);

    /// <summary>
    ///     If necessary, notifies the message broker that the specified messages couldn't be processed
    ///     successfully, to ensure that they will be consumed again.
    /// </summary>
    /// <param name="brokerMessageIdentifiers">
    ///     The identifiers of to message be rolled back.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask RollbackCoreAsync(IReadOnlyCollection<TIdentifier> brokerMessageIdentifiers);

    /// <summary>
    ///     Waits until the consuming is stopped.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask WaitUntilConsumingStoppedCoreAsync();

    /// <summary>
    ///     Handles the consumed message invoking each <see cref="IConsumerBehavior" /> in the pipeline.
    /// </summary>
    /// <param name="message">
    ///     The body of the consumed message.
    /// </param>
    /// <param name="headers">
    ///     The headers of the consumed message.
    /// </param>
    /// <param name="endpoint">
    ///     The endpoint from which the message was consumed.
    /// </param>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the consumed message.
    /// </param>
    /// <param name="sequenceStore">
    ///     The <see cref="ISequenceStore" /> to be used.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The task result contains the
    ///     <see cref="ConsumerPipelineContext" />, which can be used to inspect the sequence the message was added to. The context may be
    ///     disposed already.
    /// </returns>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Context is disposed by the TransactionHandler")]
    [SuppressMessage("ReSharper", "VirtualMemberNeverOverridden.Global", Justification = "Extension point for the broker-specific consumers")]
    protected virtual async ValueTask<ConsumerPipelineContext> HandleMessageAsync(
        byte[]? message,
        IReadOnlyCollection<MessageHeader> headers,
        ConsumerEndpoint endpoint,
        IBrokerMessageIdentifier brokerMessageIdentifier,
        ISequenceStore sequenceStore)
    {
        InboundEnvelope envelope = new(
            message != null ? new MemoryStream(message) : null,
            headers,
            endpoint,
            this,
            brokerMessageIdentifier);
        ConsumerPipelineContext context = new(envelope, this, sequenceStore, _behaviors, ServiceProvider)
        {
            StoppingToken = _processingCancellationTokenSource.Token
        };

        _statusInfo.RecordConsumedMessage(brokerMessageIdentifier);

        await ExecutePipelineAsync(context, context.StoppingToken).ConfigureAwait(false);

        return context;
    }

    /// <summary>
    ///     Called when fully connected to transitions the consumer to <see cref="ConsumerStatus.Connected" />.
    /// </summary>
    protected void SetConnectedStatus() => _statusInfo.SetConnected();

    /// <summary>
    ///     Called when the connection is lost to transitions the consumer back to <see cref="ConsumerStatus.Started" />.
    /// </summary>
    protected void RevertConnectedStatus() => _statusInfo.RevertConnected();

    /// <summary>
    ///     Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    /// <param name="disposing">
    ///     A value indicating whether the method has been called by the <c>Dispose</c> method and not from the finalizer.
    /// </param>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _isDisposed)
            return;

        StopAsync(false).SafeWait();

        Client.Initialized.RemoveHandler(OnClientConnectedAsync);
        Client.Disconnecting.RemoveHandler(OnClientDisconnectingAsync);

        _startStopSemaphore.Dispose();
        _processingCancellationTokenSource.Dispose();

        _isDisposed = true;
    }

    /// <summary>
    ///     Gets a value indicating whether the consumer is started (or will start) and is not being stopped.
    /// </summary>
    /// <returns>
    ///     A value indicating whether the consumer is started and not being stopped.
    /// </returns>
    protected bool IsStartedAndNotStopping() =>
        Client.Status is ClientStatus.Initialized or ClientStatus.Initializing && !IsStopping && (IsStarting || IsStarted);

    private static ValueTask ExecutePipelineAsync(ConsumerPipelineContext context, CancellationToken cancellationToken)
    {
        if (context.CurrentStepIndex >= context.Pipeline.Count)
            return ValueTask.CompletedTask;

        return context.Pipeline[context.CurrentStepIndex].HandleAsync(
            context,
            static (nextContext, nextCancellationToken) =>
            {
                nextContext.CurrentStepIndex++;
                return ExecutePipelineAsync(nextContext, nextCancellationToken);
            },
            cancellationToken);
    }

    private async ValueTask<bool> StopCoreAsync(
        TIdentifier? brokerMessageIdentifier,
        bool waitUntilStopped,
        bool ignoreOnceCanceled,
        CancellationToken processingCancellationToken = default)
    {
        if (!await TryWaitStartStopSemaphoreAsync(ignoreOnceCanceled).ConfigureAwait(false))
            return false;

        try
        {
            // The processing requesting the stop was canceled by a stop, which might have been followed by a restart: checked while
            // holding the semaphore, which the stop and the start hold as well
            if (processingCancellationToken.IsCancellationRequested)
            {
                _logger.LogConsumerStopIgnored(this);
                return false;
            }

            if (!TryBeginStop(brokerMessageIdentifier))
                return false;

            _logger.LogConsumerStopping(this);

            // Stop reading before notifying subscribers, which may finish as soon as their token is canceled
            await StopCoreAsync().ConfigureAwait(false);
            await _processingCancellationTokenSource.CancelAsync().ConfigureAwait(false);

            if (waitUntilStopped)
                await WaitUntilConsumingStoppedAsync().ConfigureAwait(false);

            // Reset before IsStopping, as IsStartedAndNotStopping requires
            IsStarted = false;
        }
        catch (Exception ex)
        {
            _logger.LogConsumerStopError(this, ex);

            throw;
        }
        finally
        {
            IsStopping = false;
            _startStopSemaphore.Release();
        }

        _logger.LogConsumerStopped(this);

        return true;
    }

    // A stop request for a specific message comes from its processing (e.g. from the error policies) and gives up as soon as the
    // processing is canceled: the consumer is then already being stopped, and that stop might be holding the semaphore while waiting
    // for this very processing to complete. The stop to reconnect, which may come from the processing as well, also gives up, since
    // reconnecting would restart the consumer being stopped.
    private async ValueTask<bool> TryWaitStartStopSemaphoreAsync(bool ignoreOnceCanceled)
    {
        if (!ignoreOnceCanceled)
        {
            await _startStopSemaphore.WaitAsync().ConfigureAwait(false);
            return true;
        }

        try
        {
            await _startStopSemaphore.WaitAsync(_processingCancellationTokenSource.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Disposed only when restarting (after being canceled) or disposing the consumer: the request is obsolete in either case
            _logger.LogConsumerStopIgnored(this);
            return false;
        }
    }

    private ValueTask OnClientConnectedAsync(BrokerClient client)
    {
        _statusInfo.SetStarted();
        return default;
    }

    private async ValueTask OnClientDisconnectingAsync(BrokerClient client)
    {
        // A pending start (e.g. from the Initialized handlers) must be awaited, otherwise it would leave the consumer started
        if (IsStarting || IsStarted && !IsStopping)
            await StopAsync(false).ConfigureAwait(false);
        else
            await StopCoreAsync().ConfigureAwait(false);

        await WaitUntilConsumingStoppedAsync().ConfigureAwait(false);
    }

    private async ValueTask WaitUntilConsumingStoppedAsync()
    {
        _logger.LogWaitingUntilConsumerStops(this);

        try
        {
            await WaitUntilConsumingStoppedCoreAsync().ConfigureAwait(false);

            _statusInfo.SetStopped();
        }
        finally
        {
            _logger.LogConsumerStopped(this);
        }
    }
}
