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
public abstract class Consumer<TIdentifier> : IConsumer, IConsumerRequestHandler, IConsumerShutdownHandler, IDisposable
    where TIdentifier : class, IBrokerMessageIdentifier
{
    private readonly IReadOnlyList<IConsumerBehavior> _behaviors;

    private readonly ISilverbackLogger<IConsumer> _logger;

    private readonly ConsumerStatusInfo _statusInfo;

    private readonly ConcurrentDictionary<IBrokerMessageIdentifier, int> _failedAttemptsDictionary = new();

    // Never disposed: the consumer can still be stopped while and after it's disposed (e.g. because the connection is lost), and disposing the
    // semaphore wouldn't release who is waiting for it
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "No wait handle is used, and a stop can still need it")]
    private readonly SemaphoreSlim _startStopSemaphore = new(1);

    // The lock of the client, which makes the start of the consumer atomic with the disconnect. Unlike the semaphore, it's never held while
    // waiting, and the locks of the broker are never taken while holding it, since it can be taken while holding them (e.g. by the
    // callbacks of the broker).
    private readonly System.Threading.Lock _stateLock;

    // Guarded by the state lock
    private readonly ConsumerLifecycleState _lifecycleState;

    // Canceled, holding the state lock, as soon as a stop or a reconnection is requested, or together with the subscribers when the consumer
    // stops for another reason. Nothing must register a callback on it. Its token identifies the start, since every start gets a new one,
    // and can still be read after the consumer was disposed (e.g. by a late failure): the source is never disposed, since it holds no
    // resources without callbacks nor timers.
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Read after the disposal and holding no resources")]
    [SuppressMessage("Blocker Bug", "S2930:\"IDisposables\" should be disposed", Justification = "Read after the disposal and holding no resources")]
    private CancellationTokenSource _processingTokenSource = new();

    // The start and stop flags are updated under the start/stop semaphore but read from any thread (e.g. by the consume loop and the
    // broker callbacks). They are volatile and IsStartedAndNotStopping reads them in the reverse order of their updates (the start
    // sets IsStarted before resetting IsStarting, the stop resets IsStarted before IsStopping): a starting consumer is never seen
    // as stopped, nor a stopped consumer as started.
    private volatile bool _isStarting;

    private volatile bool _isStarted;

    private volatile bool _isStopping;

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

        BrokerClient? brokerClient = Client as BrokerClient;
        _stateLock = brokerClient?.ConnectionLock ?? new System.Threading.Lock();
        _lifecycleState = brokerClient?.ConsumerState ?? new ConsumerLifecycleState();
    }

    /// <inheritdoc cref="IConsumer.Name" />
    public string Name { get; }

    /// <inheritdoc cref="IConsumerRequestHandler.ProcessingToken" />
    CancellationToken IConsumerRequestHandler.ProcessingToken => ProcessingToken;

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
    ///     Gets the <see cref="IConsumerRequestHandler" /> to be used to request a stop or a reconnection.
    /// </summary>
    internal IConsumerRequestHandler RequestHandler => this;

    /// <summary>
    ///     Gets the <see cref="IServiceProvider" /> to be used to resolve the necessary services.
    /// </summary>
    protected IServiceProvider ServiceProvider { get; }

    /// <summary>
    ///     Gets a value indicating whether the consumer is starting.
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

    /// <summary>
    ///     Gets the processing token of the last start (see <see cref="IConsumerRequestHandler.ProcessingToken" />).
    /// </summary>
    private protected CancellationToken ProcessingToken => _processingTokenSource.Token;

    /// <summary>
    ///     Gets the tokens passed to the subscribers since the last start. A stop cancels them only once the reading is stopped, since the
    ///     subscribers may finish as soon as they are canceled. A disconnect doesn't wait for the stop in progress and may cancel them after
    ///     the consumer was disposed.
    /// </summary>
    private protected SubscribersCancellation SubscribersCancellation { get; private set; } = new();

    /// <inheritdoc cref="IConsumer.TriggerReconnectAsync" />
    public ValueTask TriggerReconnectAsync()
    {
        // Ignored, like the other requests of the processing, if the calling processing belongs to an earlier start
        if (ChannelIncarnation.GetCallingProcessing(Client) is { } callingProcessing)
            callingProcessing.RequestReconnect();
        else
            RequestHandler.RequestReconnect(ProcessingToken);

        return default;
    }

    /// <inheritdoc cref="IConsumer.StartAsync" />
    public ValueTask StartAsync()
    {
        ChannelIncarnation? callingProcessing = ChannelIncarnation.GetCallingProcessing(Client);

        return ChannelIncarnation.CarryOutCallAsync(
            callingProcessing,
            () => StartCoreAsync(isByConnection: false, isCalledByProcessing: callingProcessing != null));
    }

    /// <inheritdoc cref="IConsumer.StopAsync(bool)" />
    public ValueTask StopAsync(bool waitUntilStopped = true) =>
        StopByUserAsync(waitUntilStopped, waitIfAlreadyStopped: waitUntilStopped);

    /// <inheritdoc cref="IConsumerShutdownHandler.StopForShutdownAsync" />
    ValueTask IConsumerShutdownHandler.StopForShutdownAsync() =>
        StopByUserAsync(waitUntilStopped: true, waitIfAlreadyStopped: false);

    /// <inheritdoc cref="IConsumerRequestHandler.RequestStop" />
    void IConsumerRequestHandler.RequestStop(IBrokerMessageIdentifier? brokerMessageIdentifier, CancellationToken processingToken)
    {
        if (!IsFailedMessageStillAssigned(brokerMessageIdentifier) || !TryAcceptRequest(isReconnect: false, processingToken))
            _logger.LogConsumerStopIgnored(this);
    }

    /// <inheritdoc cref="IConsumerRequestHandler.RequestReconnect" />
    void IConsumerRequestHandler.RequestReconnect(CancellationToken processingToken)
    {
        _logger.LogConsumerReconnectTriggered(this);

        if (!TryAcceptRequest(isReconnect: true, processingToken))
            _logger.LogConsumerReconnectIgnored(this);
    }

    /// <inheritdoc cref="IConsumerRequestHandler.CancelProcessing" />
    void IConsumerRequestHandler.CancelProcessing(CancellationToken processingToken)
    {
        lock (_stateLock)
        {
            if (processingToken == ProcessingToken)
                _processingTokenSource.Cancel();
        }
    }

    /// <inheritdoc cref="IConsumerRequestHandler.ResetFailedAttempts" />
    void IConsumerRequestHandler.ResetFailedAttempts(IBrokerMessageIdentifier brokerMessageIdentifier) =>
        _failedAttemptsDictionary.TryRemove(brokerMessageIdentifier, out _);

    /// <inheritdoc cref="IConsumerRequestHandler.CommitSkippedAsync" />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged, and the next commit includes the messages")]
    async ValueTask IConsumerRequestHandler.CommitSkippedAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers)
    {
        try
        {
            await CommitCoreAsync([.. brokerMessageIdentifiers.Cast<TIdentifier>()]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogConsumerCommitError(this, brokerMessageIdentifiers, ex);
        }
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
    ///     Checks whether a channel can be started: the consumer is started (or will start), isn't being stopped, and no stop or reconnection
    ///     was requested since that start.
    /// </summary>
    /// <param name="processingToken">
    ///     The processing token of the current start, to be passed to the <see cref="ChannelIncarnation" />.
    /// </param>
    /// <returns>
    ///     <c>true</c> if a channel can be started, otherwise <c>false</c>.
    /// </returns>
    internal bool TryGetStartToken(out CancellationToken processingToken)
    {
        lock (_stateLock)
        {
            processingToken = _processingTokenSource.Token;

            return IsStartedAndNotStopping() && !processingToken.IsCancellationRequested;
        }
    }

    /// <summary>
    ///     Cancels the processing without notifying the subscribers yet: its requests are ignored and no further message is processed. The
    ///     consumer must be stopped right after.
    /// </summary>
    /// <returns>
    ///     The processing token that was canceled, which identifies the start to be stopped.
    /// </returns>
    internal CancellationToken CancelProcessingToken()
    {
        lock (_stateLock)
        {
            _processingTokenSource.Cancel();

            return ProcessingToken;
        }
    }

    /// <summary>
    ///     Starts consuming. Called to resume consuming after <see cref="StopAsync(bool)" /> has been called.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask StartCoreAsync();

    /// <summary>
    ///     Stops consuming while staying connected to the message broker.
    /// </summary>
    /// <remarks>
    ///     Called before the processing is canceled, so that no further message is read when the subscribers react to the
    ///     cancellation. It must therefore not wait for the pending processing to complete. It can be called more than once and also for a
    ///     consumer that isn't started, when the client disconnects. It must not throw: the consumer would still be considered started, for
    ///     the next stop to call it again, but it might not process any message until then, and the client might stay connected.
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
    ///     Checks whether the message is still assigned to the consumer, for its failure to stop the consumer. The status of the consumer
    ///     is checked separately.
    /// </summary>
    /// <remarks>
    ///     It isn't called for the exceptions that nothing handled and that reach the reader of the message, which always stop the consumer.
    /// </remarks>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the message.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the failure of the message can stop the consumer, or <c>false</c> if it must be ignored (e.g. because the message
    ///     belongs to a partition that was revoked in the meantime).
    /// </returns>
    protected virtual bool IsStillAssigned(TIdentifier brokerMessageIdentifier) => true;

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
    /// <exception cref="OperationCanceledException">
    ///     The consumer is stopped or was requested to stop or reconnect. The message isn't processed and must be consumed again.
    /// </exception>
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
            StoppingToken = (sequenceStore as SequenceStore)?.Incarnation?.SubscribersToken ?? SubscribersCancellation.ConsumerToken
        };

        // The reading is stopped later: the message isn't acknowledged and is consumed again
        if (context.Incarnation.IsStopRequested)
        {
            context.Dispose();
            throw new OperationCanceledException("The consumer is stopping.");
        }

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
        if (!disposing)
            return;

        // Set before stopping, for a start already waiting for the previous stop to be refused
        lock (_stateLock)
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
        }

        // Waits even if called by the processing: the consumer must be stopped before being disposed
        StopCoreAsync(waitUntilStopped: false, processingToken: null, isRequestedByUser: true).SafeWait();
        CancelProcessingToken();

        Client.Initialized.RemoveHandler(OnClientConnectedAsync);
        Client.Disconnecting.RemoveHandler(OnClientDisconnectingAsync);
    }

    /// <summary>
    ///     Gets a value indicating whether the consumer is started (or will start) and is not being stopped.
    /// </summary>
    /// <returns>
    ///     A value indicating whether the consumer is started and not being stopped.
    /// </returns>
    protected bool IsStartedAndNotStopping() =>
        Client.Status == ClientStatus.Initialized && !IsStopping && (IsStarting || IsStarted);

    /// <summary>
    ///     Transitions the consumer to <see cref="ConsumerStatus.Connected" />, if it's started and not fully connected yet. A stop can't come
    ///     in between, or the stopped consumer would be reported as connected.
    /// </summary>
    private protected void SetConnectedStatusIfStarted()
    {
        lock (_stateLock)
        {
            if (IsStartedAndNotStopping() && _statusInfo.Status < ConsumerStatus.Connected)
                _statusInfo.SetConnected();
        }
    }

    /// <summary>
    ///     Starts the consumer because its client is connected, unless it was stopped by the user or by an error policy.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    private protected ValueTask StartByConnectionAsync() =>
        ChannelIncarnation.CarryOutCallAsync(null, () => StartCoreAsync(isByConnection: true, isCalledByProcessing: false));

    /// <summary>
    ///     Stops the consumer.
    /// </summary>
    /// <param name="waitUntilStopped">
    ///     A value indicating whether to wait for the processing to complete.
    /// </param>
    /// <param name="processingToken">
    ///     The processing token of the start to be stopped, for the consumer not to be stopped if it was started again since. If it's
    ///     <c>null</c> the consumer is stopped in any case, and a pending reconnection is dropped, not to start it again.
    /// </param>
    /// <param name="isRequestedByUser">
    ///     A value indicating whether the user is stopping the consumer, whose status is then <see cref="ConsumerStatus.Stopped" /> in any
    ///     case. Otherwise the caller sets the status, e.g. not to report as stopped a consumer whose lost connection is being recovered.
    /// </param>
    /// <param name="waitIfAlreadyStopped">
    ///     A value indicating whether to wait for the processing to complete also if the consumer is already stopped, for example because the
    ///     connection was lost.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    private protected async ValueTask StopCoreAsync(
        bool waitUntilStopped,
        CancellationToken? processingToken,
        bool isRequestedByUser = false,
        bool waitIfAlreadyStopped = false)
    {
        Task semaphoreTask;
        Task? stoppedProcessing = null;

        // Before waiting for the semaphore, for a later start or connect not to be undone. Atomic for the same reason as in StartCoreAsync.
        lock (_stateLock)
        {
            if (isRequestedByUser)
                _lifecycleState.IsKeptStopped = true;

            // The reconnection goes ahead as soon as its processing is completed
            if (processingToken == null)
                DropPendingReconnect();

            semaphoreTask = _startStopSemaphore.WaitAsync(CancellationToken.None);
        }

        await semaphoreTask.ConfigureAwait(false);

        try
        {
            bool isStopBegun = BeginStop(processingToken);

            // Again, since it might have been requested in the meantime. From now on it can't be, until the consumer is started again.
            if (processingToken == null)
                DropPendingReconnect();

            if (isStopBegun)
            {
                _logger.LogConsumerStopping(this);

                // Stop reading before notifying subscribers, which may finish as soon as their token is canceled. The consumer is still
                // started and processing if it fails, for the next stop to try again.
                await StopCoreAsync().ConfigureAwait(false);
                IsStarted = false;
                CancelProcessingToken();

                await CancelSubscribersAsync().ConfigureAwait(false);

                if (waitUntilStopped)
                    await WaitUntilConsumingStoppedAsync().ConfigureAwait(false);
                else if (isRequestedByUser)
                    _statusInfo.SetStopped();
            }
            else
            {
                // Whatever stopped it (e.g. a lost connection or a reconnection dropped above) might not have changed the status
                if (isRequestedByUser)
                    _statusInfo.SetStopped();

                if (!waitIfAlreadyStopped)
                    return;

                // Retrieved before the consumer can be started again, for the next processing not to be waited for
                stoppedProcessing = WaitUntilProcessingCompletedCoreAsync().AsTask();
            }
        }
        catch (Exception ex)
        {
            _logger.LogConsumerStopError(this, ex);
            throw;
        }
        finally
        {
            // Reset after IsStarted, as IsStartedAndNotStopping requires
            IsStopping = false;
            _startStopSemaphore.Release();
        }

        // Without holding the semaphore, for a slow subscriber not to delay the calls that don't wait for it (e.g. StartAsync)
        if (stoppedProcessing != null)
        {
            _logger.LogWaitingUntilConsumerStops(this);
            await stoppedProcessing.ConfigureAwait(false);

            return;
        }

        _logger.LogConsumerStopped(this);
    }

    /// <summary>
    ///     Waits until the processing found by the last stop is completed. Unlike with <see cref="WaitUntilConsumingStoppedCoreAsync" />, the
    ///     consumer can be started again meanwhile: nothing that belongs to the next start must be waited for.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    private protected virtual ValueTask WaitUntilProcessingCompletedCoreAsync() => WaitUntilConsumingStoppedCoreAsync();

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

    private async Task StartCoreAsync(bool isByConnection, bool isCalledByProcessing)
    {
        Task semaphoreTask;

        // Atomic, for concurrent calls to be carried out in the same order in which they decide whether the connections start the consumer
        lock (_stateLock)
        {
            if (isByConnection && _lifecycleState.IsKeptStopped)
                return;

            // Even if the client isn't connected, for the next connection to start the consumer. Not while an error policy is about to
            // disconnect the client.
            if (!isByConnection && _lifecycleState.PendingRequest != ConsumerLifecycleState.Request.Stop)
                _lifecycleState.IsKeptStopped = false;

            semaphoreTask = _startStopSemaphore.WaitAsync();
        }

        await semaphoreTask.ConfigureAwait(false);

        try
        {
            if (!TryBeginStart(isByConnection))
                return;

            _logger.LogConsumerStarting(this);

            await StartCoreAsync().ConfigureAwait(false);

            // Set before resetting IsStarting, as IsStartedAndNotStopping requires
            IsStarted = true;

            // Still stopped, if the client wasn't connected again since the consumer was stopped
            _statusInfo.SetStarted();
        }
        catch (Exception ex) when (IsStarting || isCalledByProcessing)
        {
            if (IsStarting)
                await StopAfterFailedStartAsync().ConfigureAwait(false);

            // Logged also when the start failed before beginning, if nobody waits to see the failure (e.g. when called by the processing)
            _logger.LogConsumerStartError(this, ex);
            throw;
        }
        finally
        {
            IsStarting = false;
            _startStopSemaphore.Release();
        }

        _logger.LogConsumerStarted(this);
    }

    // The consumer isn't started, but it might be reading already: nothing of the failed start must stay live, in the same order as when
    // stopping. The token is canceled first, for no request to be accepted and no channel to be started from here on. A stop requested
    // meanwhile is still carried out.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async ValueTask StopAfterFailedStartAsync()
    {
        CancelProcessingToken();
        DropPendingReconnect();

        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The start failure is the one to be thrown
            _logger.LogConsumerStopError(this, ex);
        }

        await CancelSubscribersAsync().ConfigureAwait(false);

        _statusInfo.SetStopped();
    }

    // A callback registered by a subscriber on its token is user code: its failure doesn't fail the stop
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async ValueTask CancelSubscribersAsync()
    {
        foreach (Task callbacks in SubscribersCancellation.CancelAll())
        {
            try
            {
                await callbacks.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogConsumerStopError(this, ex);
            }
        }
    }

    // Checks whether the consumer must be started and marks it as starting. It's atomic with the disconnect, which either finds the consumer
    // starting (and waits for it to stop it) or is found by it.
    [SuppressMessage("Blocker Bug", "S2930:\"IDisposables\" should be disposed", Justification = "The previous sources can still be read by the readers stopped without waiting")]
    private bool TryBeginStart(bool isByConnection)
    {
        lock (_stateLock)
        {
            if (IsStarted || isByConnection && _lifecycleState.IsKeptStopped)
                return false;

            Check.ThrowObjectDisposedIf(_isDisposed, this);

            if (Client.Status != ClientStatus.Initialized)
                throw new InvalidOperationException("The underlying client is not connected.");

            if (_lifecycleState.PendingRequest != ConsumerLifecycleState.Request.None)
                return false;

            // The previous sources aren't disposed, since the readers stopped without waiting can still read their tokens. The processing
            // token is replaced before setting IsStarting, for whoever sees the consumer as starting (e.g. a rebalance callback) not to get
            // the previous one.
            SubscribersCancellation = new SubscribersCancellation();
            _processingTokenSource = new CancellationTokenSource();

            IsStarting = true;

            return true;
        }
    }

    // Checks whether the consumer must be stopped and marks it as stopping: the requests of its processing are ignored from now on
    private bool BeginStop(CancellationToken? processingToken)
    {
        lock (_stateLock)
        {
            if (!IsStarted || processingToken is { } token && token != ProcessingToken)
                return false;

            IsStopping = true;

            return true;
        }
    }

    private bool IsRequestPending(CancellationToken processingToken)
    {
        lock (_stateLock)
        {
            return _lifecycleState.PendingRequest != ConsumerLifecycleState.Request.None && processingToken == ProcessingToken;
        }
    }

    // The pending stop isn't dropped with the reconnection, since the client must still be disconnected
    private void DropPendingReconnect()
    {
        lock (_stateLock)
        {
            if (_lifecycleState.PendingRequest == ConsumerLifecycleState.Request.Reconnect)
                _lifecycleState.PendingRequest = ConsumerLifecycleState.Request.None;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private bool IsFailedMessageStillAssigned(IBrokerMessageIdentifier? brokerMessageIdentifier)
    {
        if (brokerMessageIdentifier == null)
            return true;

        try
        {
            return IsStillAssigned((TIdentifier)brokerMessageIdentifier);
        }
        catch (Exception ex)
        {
            // Stop when in doubt, not to consume past the failed message
            _logger.LogConsumerStopError(this, ex);

            return true;
        }
    }

    // The request is accepted in a single step, if the processing that makes it isn't outdated: its processing token is canceled, whatever
    // follows, for no channel to process or commit any further message. No start can come in between while the request is pending. The rest
    // is carried out later, since it waits for the processing.
    private bool TryAcceptRequest(bool isReconnect, CancellationToken processingToken)
    {
        bool isAccepted = false;

        lock (_stateLock)
        {
            if (processingToken != ProcessingToken || processingToken.IsCancellationRequested)
                return false;

            _processingTokenSource.Cancel();

            if (IsStartedAndNotStopping())
            {
                if (isReconnect)
                    (Client as BrokerClient)?.SupersedeDisconnectRequest();
                else
                    _lifecycleState.IsKeptStopped = true;

                _lifecycleState.PendingRequest = isReconnect
                    ? ConsumerLifecycleState.Request.Reconnect
                    : ConsumerLifecycleState.Request.Stop;
                isAccepted = true;
            }
        }

        // The task outlives the processing: it must not inherit its async context, or its activity and the objects stored in its
        // SilverbackContext would leak into the broker callbacks and into the reconnected client. It isn't tracked by the incarnation
        // either, since it waits for the processing.
        DetachedTask.RunAsync(() => CarryOutRequestAsync(isReconnect, processingToken)).FireAndForget();

        return isAccepted;
    }

    // The client stays connected until the processing is completed, for a disconnect requested in the meantime to wait for it
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged by StopCoreAsync, or failing the disconnect as well")]
    private async Task CarryOutRequestAsync(bool isReconnect, CancellationToken processingToken)
    {
        try
        {
            await StopCoreAsync(waitUntilStopped: false, processingToken).ConfigureAwait(false);

            if (IsRequestPending(processingToken))
            {
                Task canceledProcessing = WaitUntilConsumingStoppedCoreAsync().AsTask();

                // The consumer can't be started while the request is pending: if it still is, this isn't the processing of a newer start
                if (IsRequestPending(processingToken))
                    await canceledProcessing.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Disconnecting the client stops the reading, trying again if it failed, and waits for the processing
        }

        Func<Task>? disconnect = null;

        lock (_stateLock)
        {
            // The consumer might have been stopped, or the client disconnected, and another request made in the meantime
            if (IsRequestPending(processingToken))
            {
                _lifecycleState.PendingRequest = ConsumerLifecycleState.Request.None;
                disconnect = TryBeginDisconnect(isReconnect);
            }
        }

        if (disconnect != null)
            await disconnect.Invoke().ConfigureAwait(false);
        else if (isReconnect)
            _logger.LogConsumerReconnectIgnored(this);
    }

    private Func<Task>? TryBeginDisconnect(bool isReconnect)
    {
        if (Client is BrokerClient brokerClient)
            return brokerClient.TryBeginDisconnect(isReconnect);

        if (Client.Status != ClientStatus.Initialized)
            return null;

        return async () =>
        {
            if (isReconnect)
                await Client.ReconnectAsync().ConfigureAwait(false);
            else
                await Client.DisconnectAsync().ConfigureAwait(false);
        };
    }

    private ValueTask OnClientConnectedAsync(BrokerClient client)
    {
        lock (_stateLock)
        {
            // The client might have been disconnected in the meantime
            if (!_lifecycleState.IsKeptStopped && Client.Status == ClientStatus.Initialized)
                _statusInfo.SetStarted();
        }

        return default;
    }

    private async ValueTask OnClientDisconnectingAsync(BrokerClient client)
    {
        // Whoever disconnects the client decides whether to connect it again. No other request can be accepted in the meantime.
        lock (_stateLock)
        {
            _lifecycleState.PendingRequest = ConsumerLifecycleState.Request.None;
        }

        // A pending start (e.g. from the Initialized handlers) must be awaited, otherwise it would leave the consumer started. A stop in
        // progress isn't waited for, since it can be waiting for this disconnect.
        if (IsStarting || IsStarted && !IsStopping)
            await StopCoreAsync(waitUntilStopped: false, processingToken: null).ConfigureAwait(false);
        else
            await StopCoreAsync().ConfigureAwait(false);

        await WaitUntilConsumingStoppedAsync().ConfigureAwait(false);
    }

    private ValueTask StopByUserAsync(bool waitUntilStopped, bool waitIfAlreadyStopped)
    {
        ChannelIncarnation? callingProcessing = ChannelIncarnation.GetCallingProcessing(Client);

        // No further message must be processed, even if a start or stop in progress delays this stop
        callingProcessing?.CancelProcessing();

        return ChannelIncarnation.CarryOutCallAsync(
            callingProcessing,
            () => StopCoreAsync(waitUntilStopped, processingToken: null, isRequestedByUser: true, waitIfAlreadyStopped).AsTask());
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
