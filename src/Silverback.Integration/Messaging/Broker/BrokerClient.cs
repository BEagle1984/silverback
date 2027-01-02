// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <inheritdoc cref="IBrokerClient" />
public abstract class BrokerClient : IBrokerClient
{
    private readonly TimeProvider _timeProvider;

    private readonly ISilverbackLogger _logger;

    // The reconnections superseded while a transition is running: their callers return once it has ended
    private readonly List<ClientReconnection> _supersededReconnections = [];

    // What the latest request asked for. It doesn't start a connect by itself: it decides whether a reconnection may connect, and whether an
    // ongoing connect must be followed by a disconnect.
    private bool _isTargetConnected = true;

    // The connect that is running or that established the current connection
    private LifecycleAttempt? _connection;

    // The connect that follows the running disconnect or the pending stop
    private LifecycleAttempt? _nextConnect;

    // The disconnect that is running or that follows the running connect
    private LifecycleAttempt? _disconnectAttempt;

    // Set until the client is successfully connected again. While the client is disconnected, the worker is waiting for the retry delay.
    private ClientReconnection? _reconnection;

    // Shared by all the transitions until the client is at rest, since a handler can wait for a task started by an earlier one
    private LifecycleCallScope? _transitionsScope;

    private bool _isCleaningUp; // The running disconnect follows a failed Initialized handler

    private bool _isDisconnectFinal;

    private bool _wasEverConnecting;

    private bool _isWorkerRunning;

    private Task _workerTask = Task.CompletedTask;

    private bool _isDisposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="BrokerClient" /> class.
    /// </summary>
    /// <param name="name">
    ///     The client name. Must not be empty.
    /// </param>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to wait before retrying a failed reconnection.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    protected BrokerClient(string name, TimeProvider timeProvider, ISilverbackLogger logger)
    {
        Name = Check.NotNullOrEmpty(name);
        _timeProvider = Check.NotNull(timeProvider);
        _logger = Check.NotNull(logger);
    }

    /// <summary>
    ///     Finalizes an instance of the <see cref="BrokerClient" /> class.
    /// </summary>
    ~BrokerClient() => Dispose(false);

    /// <inheritdoc cref="IBrokerClient.Name" />
    public string Name { get; }

    /// <inheritdoc cref="IBrokerClient.DisplayName" />
    public string DisplayName => Name;

    /// <inheritdoc cref="IBrokerClient.Initializing" />
    public AsyncEvent<BrokerClient> Initializing { get; } = new();

    /// <inheritdoc cref="IBrokerClient.Initialized" />
    public AsyncEvent<BrokerClient> Initialized { get; } = new();

    /// <inheritdoc cref="IBrokerClient.Disconnecting" />
    public AsyncEvent<BrokerClient> Disconnecting { get; } = new();

    /// <inheritdoc cref="IBrokerClient.Disconnected" />
    public AsyncEvent<BrokerClient> Disconnected { get; } = new();

    /// <inheritdoc cref="IBrokerClient.Status" />
    public ClientStatus Status { get; private set; }

    // Guards the whole state, and is held only to accept a request or to change the status: no handler is invoked and nothing is awaited in
    // the meantime. The consumer takes it as well to start: a start either precedes a disconnect or finds the client disconnecting. No other
    // lock can be taken while holding it.
    internal System.Threading.Lock ConnectionLock { get; } = new();

    // Guarded by the ConnectionLock
    internal ConsumerLifecycleState ConsumerState { get; } = new();

    /// <summary>
    ///     Gets a value indicating whether the client is being disconnected, or is about to be: a client that keeps itself connected mustn't
    ///     establish a lost connection again in the meantime.
    /// </summary>
    internal bool IsDisconnectOngoing
    {
        get
        {
            lock (ConnectionLock)
            {
                return Status == ClientStatus.Disconnecting || ConsumerState.PendingRequest != ConsumerLifecycleState.Request.None;
            }
        }
    }

    /// <summary>
    ///     Gets a value indicating whether an error policy is stopping the consumer and is about to disconnect the client.
    /// </summary>
    internal bool IsStopPending =>
        Status == ClientStatus.Initialized && ConsumerState.PendingRequest == ConsumerLifecycleState.Request.Stop;

    /// <inheritdoc cref="IDisposable.Dispose" />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc cref="IAsyncDisposable.DisposeAsync" />
    public async ValueTask DisposeAsync()
    {
        await DisposeCoreAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc cref="IBrokerClient.ConnectAsync" />
    public ValueTask ConnectAsync() => Accept(isInside => RequestConnectAsync(isRetry: false, isInside)).WaitIfAllowedAsync();

    /// <inheritdoc cref="IBrokerClient.DisconnectAsync" />
    public ValueTask DisconnectAsync()
    {
        ChannelIncarnation.GetCallingProcessing(this)?.CancelProcessing();

        return AcceptDisconnect(isFinal: false).WaitIfAllowedAsync();
    }

    /// <inheritdoc cref="IBrokerClient.ReconnectAsync" />
    public ValueTask ReconnectAsync()
    {
        ChannelIncarnation.GetCallingProcessing(this)?.CancelProcessing();

        return Accept(RequestReconnectAsync).WaitIfAllowedAsync();
    }

    /// <summary>
    ///     Accepts a connect without waiting for it.
    /// </summary>
    /// <param name="isRetry">
    ///     A value indicating whether a connect that failed is repeated. Unlike <see cref="ConnectAsync" />, it then neither starts a
    ///     consumer that was stopped in the meantime, nor connects the client if it was disconnected.
    /// </param>
    /// <returns>
    ///     The accepted call, whose completion is the one of the current connection if the client is connected already: its
    ///     <see cref="Initialized" /> handlers can still be running.
    /// </returns>
    internal AcceptedCall AcceptConnect(bool isRetry)
    {
        lock (ConnectionLock)
        {
            if (Status == ClientStatus.Initialized && !IsStopPending)
                return new AcceptedCall(_connection!.Task, !LifecycleCallScope.IsInsideAny) { WasConnected = true };

            bool wasConnecting = Status == ClientStatus.Initializing;

            return Accept(isInside => RequestConnectAsync(isRetry, isInside)) with { WasConnected = wasConnecting };
        }
    }

    /// <summary>
    ///     Accepts a disconnect without waiting for it.
    /// </summary>
    /// <param name="isFinal">
    ///     A value indicating whether the connects must be ignored from now on, whatever the status of the client, until
    ///     <see cref="AllowConnect" /> is called.
    /// </param>
    /// <returns>
    ///     The accepted call.
    /// </returns>
    internal AcceptedCall AcceptDisconnect(bool isFinal)
    {
        lock (ConnectionLock)
        {
            _isDisconnectFinal |= isFinal;

            return Accept(_ => RequestDisconnectAsync());
        }
    }

    /// <summary>
    ///     Lets the client be connected again after a final disconnect (see <see cref="AcceptDisconnect" />).
    /// </summary>
    internal void AllowConnect()
    {
        lock (ConnectionLock)
        {
            _isDisconnectFinal = false;
        }
    }

    /// <summary>
    ///     Begins to disconnect the client, if it's connected, in the same step in which the consumer completes its own request.
    /// </summary>
    /// <param name="isReconnecting">
    ///     A value indicating whether the client must be connected again. Otherwise it's connected again only if
    ///     <see cref="ConnectAsync" /> was called after the consumer accepted the request to stop.
    /// </param>
    /// <returns>
    ///     The function that waits until the request is carried out. It's <c>null</c> if the client isn't connected.
    /// </returns>
    internal Func<Task>? TryBeginDisconnect(bool isReconnecting)
    {
        lock (ConnectionLock)
        {
            if (Status != ClientStatus.Initialized)
                return null;

            Task completion;

            if (isReconnecting)
                completion = RequestReconnectAsync(isInside: false);
            else if (_nextConnect != null)
                completion = BeginDisconnecting().Task;
            else
                completion = RequestDisconnectAsync();

            return () => completion;
        }
    }

    /// <summary>
    ///     Does nothing: a client that is connected has no disconnect to be superseded.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Called by the consumer on its client")]
    internal void SupersedeDisconnectRequest()
    {
        // The consumer calls it when accepting a request to reconnect
    }

    /// <summary>
    ///     Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    /// <param name="disposing">
    ///     A value indicating whether the method has been called by the <c>Dispose</c> method and not from the finalizer.
    /// </param>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
            return;

        DisposeClientAsync().SafeWait();
    }

    /// <inheritdoc cref="IAsyncDisposable.DisposeAsync" />
    protected virtual ValueTask DisposeCoreAsync() => DisposeClientAsync();

    /// <summary>
    ///     Called when <see cref="ConnectAsync()" /> is called to initialize the client.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask ConnectCoreAsync();

    /// <summary>
    ///     Called when <see cref="DisconnectAsync()" /> is called to disconnect the client.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    protected abstract ValueTask DisconnectCoreAsync();

    /// <summary>
    ///     Invokes the callbacks that precede the disconnection, after the <see cref="Disconnecting" /> handlers. It must invoke all of them,
    ///     and then throw an <see cref="AggregateException" /> if several ones failed.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    private protected virtual ValueTask InvokeDisconnectingCallbacksAsync() => ValueTask.CompletedTask;

    /// <summary>
    ///     Aborts an ongoing attempt to establish a lost connection again. Called while holding the <see cref="ConnectionLock" />, as soon as
    ///     a disconnection is accepted, also if the client is then connected again.
    /// </summary>
    private protected virtual void AbortReconnection()
    {
    }

    /// <summary>
    ///     Invokes the function marking its calls as made from inside this client (see <see cref="LifecycleCallScope" />): to be used for the
    ///     handlers that aren't invoked by a transition, but that a disconnection waits for.
    /// </summary>
    /// <param name="function">
    ///     The function to be invoked.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    private protected async ValueTask InvokeInsideAsync(Func<ValueTask> function)
    {
        LifecycleCallScope scope = new(this, isHoldingBackClient: true);
        scope.Enter();

        try
        {
            await function.Invoke().ConfigureAwait(false);
        }
        finally
        {
            scope.End();
        }
    }

    // Accepts the request in a single step, which decides whether the caller can wait for it
    private AcceptedCall Accept(Func<bool, Task> request)
    {
        lock (ConnectionLock)
        {
            bool isInTransition = Status is ClientStatus.Initializing or ClientStatus.Disconnecting || IsStopPending;
            bool canWait = LifecycleCallScope.CanWaitFor(this, isInTransition);

            return new AcceptedCall(request.Invoke(LifecycleCallScope.IsInside(this)), canWait);
        }
    }

    // Like the other methods that accept a request or change the state, it requires the lock
    private Task RequestConnectAsync(bool isRetry, bool isInside)
    {
        if (_isDisposed || _isDisconnectFinal || isRetry && !_isTargetConnected)
            return Task.CompletedTask;

        if (Status == ClientStatus.Initialized && (isRetry || !IsStopPending))
            return Task.CompletedTask;

        // From here on and not once connecting, for a stop that comes in between to last
        if (!isRetry || !_wasEverConnecting)
            ConsumerState.IsKeptStopped = false;

        _wasEverConnecting = true;
        _isTargetConnected = true;

        // Supersede the disconnect that hasn't begun yet
        if (Status == ClientStatus.Initializing)
        {
            _disconnectAttempt?.Complete();
            _disconnectAttempt = null;
        }

        if (isInside && _isCleaningUp)
            return ReconnectAfterDelayAsync();

        return Status switch
        {
            ClientStatus.Disconnected => BeginConnecting().Task,
            ClientStatus.Initializing => _connection!.Task,
            _ => (_nextConnect ??= new LifecycleAttempt()).Task
        };
    }

    private Task RequestReconnectAsync(bool isInside)
    {
        if (!_isTargetConnected || IsStopPending)
            return Task.CompletedTask;

        // The first connection starts the consumer in any case
        if (!_wasEverConnecting)
            ConsumerState.IsKeptStopped = false;

        _wasEverConnecting = true;

        if (isInside && _isCleaningUp)
            return ReconnectAfterDelayAsync();

        _reconnection ??= new ClientReconnection();

        if (Status == ClientStatus.Disconnected)
            BeginConnecting();
        else if (Status == ClientStatus.Initialized)
            BeginDisconnecting();

        if (Status == ClientStatus.Disconnecting)
            _nextConnect ??= new LifecycleAttempt();

        return _reconnection.Task;
    }

    // A handler that always connects again after a failed Initialized handler would otherwise make the client connect and disconnect in a loop
    // without a pause
    private Task ReconnectAfterDelayAsync() => (_reconnection ??= new ClientReconnection()).Task;

    private Task RequestDisconnectAsync()
    {
        _isTargetConnected = false;

        _nextConnect?.Complete();
        _nextConnect = null;

        Task completion = Status switch
        {
            ClientStatus.Initializing => (_disconnectAttempt ??= new LifecycleAttempt()).Task,
            ClientStatus.Initialized => BeginDisconnecting().Task,
            ClientStatus.Disconnecting => _disconnectAttempt!.Task,
            _ => Task.CompletedTask
        };

        EndReconnection();

        return completion;
    }

    private LifecycleAttempt BeginConnecting()
    {
        Status = ClientStatus.Initializing;
        _connection = _nextConnect ?? new LifecycleAttempt();
        _nextConnect = null;
        _reconnection?.EndDelay();
        EnsureWorkerIsRunning();

        return _connection;
    }

    private LifecycleAttempt BeginDisconnecting()
    {
        Status = ClientStatus.Disconnecting;
        _connection = null;
        _disconnectAttempt ??= new LifecycleAttempt();
        AbortReconnection();
        EnsureWorkerIsRunning();

        return _disconnectAttempt;
    }

    private void SetAtRest(ClientStatus status)
    {
        Status = status;
        _transitionsScope!.End();
        _transitionsScope = null;
    }

    private void EndReconnection()
    {
        if (_reconnection == null)
            return;

        _reconnection.EndDelay();

        if (Status is ClientStatus.Initializing or ClientStatus.Disconnecting)
            _supersededReconnections.Add(_reconnection);
        else
            _reconnection.Complete();

        _reconnection = null;
    }

    private void CompleteSupersededReconnections()
    {
        _supersededReconnections.ForEach(reconnection => reconnection.Complete());
        _supersededReconnections.Clear();
    }

    // Waits only for the worker, which leaves the client disconnected, and not for the Initialized handlers: they can be waiting for the
    // client to be disconnected
    private ValueTask DisposeClientAsync() =>
        Accept(_ =>
        {
            RequestDisconnectAsync().FireAndForget();
            _isDisposed = true;

            return _workerTask;
        }).WaitIfAllowedAsync();

    // The worker runs on another thread, to never invoke a handler while holding the lock, and without the context of the caller, which
    // could be the one of a message being processed. It's a thread of its own, since the callers can block the ones of the pool while waiting
    // for it (e.g. to create a transactional producer): with enough of them, no thread would be left to connect.
    private void EnsureWorkerIsRunning()
    {
        if (_isWorkerRunning)
            return;

        _isWorkerRunning = true;
        _workerTask = DetachedTask.RunOnDedicatedThreadAsync(RunWorkerAsync);
    }

    // Runs all the transitions, one at a time, until the client is at rest
    private async Task RunWorkerAsync()
    {
        while (GetNextStep() is { } step)
        {
            await step.Invoke().ConfigureAwait(false);
        }
    }

    private Func<Task>? GetNextStep()
    {
        lock (ConnectionLock)
        {
            if (Status is ClientStatus.Initializing or ClientStatus.Disconnecting)
            {
                _transitionsScope ??= new LifecycleCallScope(this, isHoldingBackClient: true);
                _transitionsScope.Enter();

                return Status == ClientStatus.Initializing ? ConnectTransitionAsync : DisconnectTransitionAsync;
            }

            if (Status == ClientStatus.Disconnected && _reconnection is { } reconnection)
            {
                CancellationToken delayToken = reconnection.BeginDelay();

                return () => ConnectAfterDelayAsync(reconnection, delayToken);
            }

            _isWorkerRunning = false;

            return null;
        }
    }

    private async Task ConnectAfterDelayAsync(ClientReconnection reconnection, CancellationToken delayToken)
    {
        // WhenAny never throws, also if the delay is canceled
        await Task.WhenAny(_timeProvider.DelayAsync(BrokerConstants.ConsumerReconnectRetryDelay, delayToken)).ConfigureAwait(false);

        lock (ConnectionLock)
        {
            // Another request might have begun to connect, or ended the reconnection
            if (Status == ClientStatus.Disconnected && _reconnection == reconnection)
                BeginConnecting();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged and thrown to the callers")]
    private async Task ConnectTransitionAsync()
    {
        _logger.LogBrokerClientInitializing(this);

        try
        {
            await Initializing.InvokeAsync(this).ConfigureAwait(false);
            await ConnectCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogBrokerClientInitializeError(this, ex);

            if (CompleteFailedConnect(ex))
                _logger.LogBrokerClientReconnectError(this, BrokerConstants.ConsumerReconnectRetryDelay, ex);

            return;
        }

        lock (ConnectionLock)
        {
            CompleteSupersededReconnections();
            LifecycleAttempt connection = _connection!;

            if (_isTargetConnected)
            {
                // Set before raising the event: its handlers start consuming and can take arbitrarily long, while the messages being
                // processed already need a fully working client (e.g. to commit or to disconnect after a fatal error)
                SetAtRest(ClientStatus.Initialized);
                DetachedTask.RunOnDedicatedThreadAsync(() => InvokeInitializedHandlersAsync(connection)).FireAndForget();
            }
            else
            {
                connection.Complete();
                BeginDisconnecting();
            }
        }
    }

    // Returns whether the connect is going to be repeated
    private bool CompleteFailedConnect(Exception failure)
    {
        lock (ConnectionLock)
        {
            SetAtRest(ClientStatus.Disconnected);
            CompleteSupersededReconnections();

            _connection!.Complete(_isTargetConnected ? failure : null);
            _connection = null;

            // There's nothing to be disconnected
            _disconnectAttempt?.Complete();
            _disconnectAttempt = null;

            return _reconnection != null;
        }
    }

    // No transition waits for these handlers
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged and thrown to the callers")]
    private async Task InvokeInitializedHandlersAsync(LifecycleAttempt connection)
    {
        if (!IsCurrentConnection(connection))
        {
            connection.Complete();
            return;
        }

        LifecycleCallScope scope = new(this, isHoldingBackClient: false);
        scope.Enter();

        try
        {
            await Initialized.InvokeAsync(this).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            scope.End();
            _logger.LogBrokerClientInitializeError(this, ex);

            await CleanUpFailedConnectionAsync(connection, ex).ConfigureAwait(false);

            return;
        }

        scope.End();
        _logger.LogBrokerClientInitialized(this);

        lock (ConnectionLock)
        {
            if (IsCurrentConnection(connection))
                EndReconnection();
        }

        connection.Complete();
    }

    private async Task CleanUpFailedConnectionAsync(LifecycleAttempt connection, Exception failure)
    {
        Task cleanUpTask;
        bool isReconnecting;

        lock (ConnectionLock)
        {
            // The client was disconnected in the meantime, and possibly connected again
            if (!IsCurrentConnection(connection))
            {
                connection.Complete();
                return;
            }

            // The disconnection completes the pending stop: the client must then stay disconnected, unless ConnectAsync was called after it
            bool isCompletingStop = IsStopPending && _nextConnect == null;

            cleanUpTask = BeginDisconnecting().Task;
            _isCleaningUp = true;

            if (isCompletingStop)
            {
                _isTargetConnected = false;
                EndReconnection();
            }

            isReconnecting = _reconnection != null;
        }

        if (isReconnecting)
            _logger.LogBrokerClientReconnectError(this, BrokerConstants.ConsumerReconnectRetryDelay, failure);

        // WhenAny never throws: a failure of the disconnection is logged already
        await Task.WhenAny(cleanUpTask).ConfigureAwait(false);

        connection.Complete(failure);
    }

    private bool IsCurrentConnection(LifecycleAttempt connection)
    {
        lock (ConnectionLock)
        {
            return Status == ClientStatus.Initialized && _connection == connection;
        }
    }

    // Each step is executed even if an earlier one failed, for the client to always end disconnected
    private async Task DisconnectTransitionAsync()
    {
        _logger.LogBrokerClientDisconnecting(this);

        List<Exception> failures = [];

        await TryInvokeStepAsync(() => Disconnecting.InvokeAllDespiteFailuresAsync(this), failures).ConfigureAwait(false);
        await TryInvokeStepAsync(InvokeDisconnectingCallbacksAsync, failures).ConfigureAwait(false);
        await TryInvokeStepAsync(DisconnectCoreAsync, failures).ConfigureAwait(false);
        await TryInvokeStepAsync(() => Disconnected.InvokeAllDespiteFailuresAsync(this), failures).ConfigureAwait(false);

        _logger.LogBrokerClientDisconnected(this);

        lock (ConnectionLock)
        {
            _isCleaningUp = false;
            CompleteSupersededReconnections();

            LifecycleAttempt disconnectAttempt = _disconnectAttempt!;
            _disconnectAttempt = null;

            if (_nextConnect == null)
                SetAtRest(ClientStatus.Disconnected);
            else
                BeginConnecting();

            disconnectAttempt.Complete(failures.Count > 1 ? new AggregateException(failures) : failures.FirstOrDefault());
        }
    }

    // An AggregateException holds the failures of several handlers, each one logged and reported on its own
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged and thrown to the callers")]
    private async Task TryInvokeStepAsync(Func<ValueTask> step, List<Exception> failures)
    {
        try
        {
            await step.Invoke().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            foreach (Exception failure in ex is AggregateException aggregateException ? aggregateException.InnerExceptions : [ex])
            {
                _logger.LogBrokerClientDisconnectError(this, failure);
                failures.Add(failure);
            }
        }
    }
}
