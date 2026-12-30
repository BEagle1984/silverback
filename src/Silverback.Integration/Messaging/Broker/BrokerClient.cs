// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.ExceptionServices;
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

    // Canceled when a disconnect is requested. A connect replaces it, superseding the disconnects requested before.
    private CancellationTokenSource _disconnectCancellationTokenSource = new();

    // Completed when the ongoing connect leaves the Initializing status, for the disposal to wait for it. The Initialized handlers
    // aren't waited for: they run once the client is connected and may wait for it to be disconnected.
    private Task _connectTask = Task.CompletedTask;

    // Completed when the ongoing disconnect ends, for the disposal to wait for it
    private Task _disconnectTask = Task.CompletedTask;

    private bool _isDisposed;

    // Holds the ClientStatus: connect and disconnect enter Initializing and Disconnecting atomically, so concurrent calls can't
    // both run their flow
    private int _status;

    private int _connectionId; // Incremented by every connect, to recognize a failing connect outdated by a reconnect

    // Set to 1 when the disconnection following a failed connect fails as well: the client is left initialized, to be disconnected
    // before connecting again. It's changed only by the flow that holds the Disconnecting status, and checked by the next connect.
    private int _isDisconnectPending;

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
    public ClientStatus Status
    {
        get => (ClientStatus)_status;
        private set => _status = (int)value;
    }

    // Makes the disconnect requests atomic with the connect requests and with the connect setting the status after ConnectCoreAsync,
    // so that the latest request wins. It also guards the entering of the Disconnecting status with the tracking of the disconnect,
    // and the replacement and the disposal of the token source. The consumer takes it as well to start: a start either precedes a
    // disconnect or finds the client disconnecting.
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

    // A failed connect left the client initialized but still to be disconnected and connected again
    internal bool IsDisconnectPending => _isDisconnectPending == 1;

    /// <summary>
    ///     Gets a value indicating whether the client knows that it isn't connected to the broker, whether the connection was lost or never
    ///     established: there's no connection to be kept, if a handler fails while the client is being disconnected.
    /// </summary>
    private protected virtual bool IsConnectionLost => false;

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
    public ValueTask ConnectAsync() =>
        ChannelIncarnation.CarryOutCallAsync(null, () => ConnectAsync(isReconnecting: false, mustStartConsumer: true).AsTask());

    /// <inheritdoc cref="IBrokerClient.DisconnectAsync" />
    public ValueTask DisconnectAsync()
    {
        ChannelIncarnation? callingProcessing = ChannelIncarnation.GetCallingProcessing(this);
        callingProcessing?.CancelProcessing();

        return ChannelIncarnation.CarryOutCallAsync(
            callingProcessing,
            async () => ThrowIfFailed(await DisconnectAsync(false).ConfigureAwait(false)));
    }

    /// <inheritdoc cref="IBrokerClient.ReconnectAsync" />
    public ValueTask ReconnectAsync()
    {
        ChannelIncarnation? callingProcessing = ChannelIncarnation.GetCallingProcessing(this);
        callingProcessing?.CancelProcessing();

        return ChannelIncarnation.CarryOutCallAsync(
            callingProcessing,
            () =>
            {
                // Clear trace context to avoid the consume loop to be tracked under the current message traceId
                Activity.Current = null;

                TaskCompletionSource? disconnectCompletion = null;

                lock (ConnectionLock)
                {
                    // The pending stop goes on and disconnects the client
                    if (ConsumerState.PendingRequest == ConsumerLifecycleState.Request.Stop)
                        return Task.CompletedTask;

                    if (!_isDisposed && Status == ClientStatus.Initialized)
                    {
                        SupersedeDisconnectRequest();
                        disconnectCompletion = BeginDisconnect();
                    }
                    else if (_connectionId == 0)
                    {
                        // The first connection starts the consumer in any case
                        ConsumerState.IsKeptStopped = false;
                    }
                }

                return ReconnectCoreFlowAsync(disconnectCompletion).AsTask();
            });
    }

    /// <summary>
    ///     Repeats a <see cref="ConnectAsync()" /> that failed. Unlike the first one, it doesn't start a consumer that was stopped in the
    ///     meantime, nor connect its client if it was disconnected.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    internal ValueTask RetryConnectAsync() =>
        ChannelIncarnation.CarryOutCallAsync(null, () => ConnectAsync(isReconnecting: false, mustStartConsumer: false).AsTask());

    /// <summary>
    ///     Enters the <see cref="ClientStatus.Disconnecting" /> status, if the client is connected, for the disconnection to be completed
    ///     later. No connect, disconnect or reconnection can come in between.
    /// </summary>
    /// <param name="isReconnecting">
    ///     A value indicating whether the client must be connected again, unless a disconnect was requested and not superseded.
    /// </param>
    /// <returns>
    ///     The function that completes the disconnection, and connects the client again if requested, which must be invoked. It's <c>null</c>
    ///     if the client isn't connected or is being disposed.
    /// </returns>
    internal Func<Task>? TryBeginDisconnect(bool isReconnecting)
    {
        lock (ConnectionLock)
        {
            if (_isDisposed || Status != ClientStatus.Initialized)
                return null;

            if (!isReconnecting)
                RequestDisconnectAsync().FireAndForget();

            TaskCompletionSource disconnectCompletion = BeginDisconnect();

            return async () =>
            {
                if (isReconnecting)
                    await ReconnectCoreFlowAsync(disconnectCompletion).ConfigureAwait(false);
                else
                    await DisconnectCoreFlowAsync(false, disconnectCompletion).ConfigureAwait(false);
            };
        }
    }

    /// <summary>
    ///     Supersedes the disconnects requested before, which would otherwise prevent the client from being connected again (e.g. one that
    ///     failed and left the client connected). Requires the <see cref="ConnectionLock" />.
    /// </summary>
    internal void SupersedeDisconnectRequest()
    {
        // Not disposed, since a concurrent disconnect could still be canceling it. Being canceled, it holds no resources. The one of a
        // client being disposed isn't replaced, since it must be canceled before being disposed.
        if (!_isDisposed && _disconnectCancellationTokenSource.IsCancellationRequested)
            _disconnectCancellationTokenSource = new CancellationTokenSource();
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
    ///     Invokes the callbacks that precede the disconnection, after the <see cref="Disconnecting" /> handlers.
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

    private static void ThrowIfFailed(Exception? failure)
    {
        if (failure != null)
            ExceptionDispatchInfo.Throw(failure);
    }

    private async ValueTask ConnectAsync(bool isReconnecting, bool mustStartConsumer)
    {
        // A connect supersedes the disconnects requested before it is called, also those an ongoing connect would otherwise honor
        // after ConnectCoreAsync, for the latest request to win. A reconnect instead stops at any disconnect requested since it started.
        if (!isReconnecting)
        {
            lock (ConnectionLock)
            {
                if (_isDisposed)
                    return;

                // Disconnected on purpose since the first attempt (e.g. by an error policy): it would be connected with its consumer stopped,
                // and a ConnectAsync, which starts the consumer, would then be ignored
                if (!mustStartConsumer && ConsumerState.IsKeptStopped && _disconnectCancellationTokenSource.IsCancellationRequested)
                    return;

                SupersedeDisconnectRequest();

                // From here on and not once connecting, for a stop that comes in between to last. Also if the connect is then ignored, since
                // it lets the ongoing connect or reconnection go on, but not if the client is connected already.
                if (mustStartConsumer && (Status != ClientStatus.Initialized || IsDisconnectPending))
                    ConsumerState.IsKeptStopped = false;
            }
        }

        // A failed connect whose disconnection failed as well left the client initialized: disconnect it first, without canceling
        // the reconnection, since the connect follows. The flag isn't cleared here: a concurrent disconnect may hold the status and fail.
        if (_isDisconnectPending == 1)
            await DisconnectAsync(true, true).ConfigureAwait(false);

        TaskCompletionSource connectCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int connectionId;

        lock (ConnectionLock)
        {
            // A disconnect requested meanwhile (e.g. by the Disconnecting handlers stopping after a fatal error) cancels the connect.
            // A connect while connecting or disconnecting is ignored.
            if (_isDisposed ||
                _disconnectCancellationTokenSource.IsCancellationRequested ||
                !TryChangeStatus(ClientStatus.Disconnected, ClientStatus.Initializing))
            {
                return;
            }

            connectionId = Interlocked.Increment(ref _connectionId);
            _connectTask = connectCompletion.Task;
        }

        try
        {
            await ConnectCoreFlowAsync(connectionId, connectCompletion).ConfigureAwait(false);
        }
        finally
        {
            connectCompletion.TrySetResult();
        }
    }

    private async ValueTask ConnectCoreFlowAsync(int connectionId, TaskCompletionSource connectCompletion)
    {
        bool isStatusInitialized = false;
        TaskCompletionSource? disconnectCompletion = null;

        try
        {
            _logger.LogBrokerClientInitializing(this);

            await Initializing.InvokeAsync(this).ConfigureAwait(false);

            await ConnectCoreAsync().ConfigureAwait(false);

            // Initialized is set before raising the event: its handlers start consuming and can take arbitrarily long, while the
            // messages being processed already need a fully working client (e.g. to commit or to disconnect after a fatal error).
            // A disconnect requested until now, and not superseded by a later connect, returned without disconnecting the client,
            // which wasn't initialized yet: the status goes to Disconnecting instead, for no concurrent disconnect or reconnect to take
            // over, and the client is disconnected here.
            lock (ConnectionLock)
            {
                if (_disconnectCancellationTokenSource.IsCancellationRequested)
                    disconnectCompletion = BeginDisconnect();
                else
                    Status = ClientStatus.Initialized;

                connectCompletion.SetResult();
            }

            if (disconnectCompletion == null)
            {
                isStatusInitialized = true;

                await Initialized.InvokeAsync(this).ConfigureAwait(false);

                _logger.LogBrokerClientInitialized(this);
            }
        }
        catch (Exception ex)
        {
            // Nothing else changes the status while initializing
            if (!isStatusInitialized)
                Status = ClientStatus.Disconnected;

            _logger.LogBrokerClientInitializeError(this, ex);

            // After the Initialized status the client is really connected, unless a concurrent disconnect or reconnect already took over
            if (isStatusInitialized)
                await DisconnectAfterFailedConnectAsync(connectionId).ConfigureAwait(false);

            throw;
        }

        if (disconnectCompletion != null)
            await DisconnectRequestedWhileConnectingAsync(disconnectCompletion).ConfigureAwait(false);
    }

    // Returns the failure that didn't prevent the disconnection, if any (see DisconnectCoreFlowAsync)
    private async ValueTask<Exception?> DisconnectAsync(bool isRestarting, bool isAfterFailedConnect = false, int? expectedConnectionId = null)
    {
        Task requestTask = Task.CompletedTask;
        TaskCompletionSource? disconnectCompletion = null;

        // The disconnect is requested and begun in a single step, for no connect to come in between. A concurrent or reentrant call
        // returns without waiting for the ongoing disconnect, which would deadlock when called from the Disconnecting handlers or from
        // code they wait for. Likewise, it doesn't wait for the ongoing connect, which then disconnects the client itself.
        lock (ConnectionLock)
        {
            if (expectedConnectionId != null && _connectionId != expectedConnectionId)
                return null;

            // Any disconnection completes the pending stop of an error policy, also the one that follows a failed connect: the client must then
            // stay disconnected, unless ConnectAsync was called after the stop
            bool isCompletingStop = ConsumerState is { PendingRequest: ConsumerLifecycleState.Request.Stop, IsKeptStopped: true };

            if (!isRestarting || isCompletingStop)
                requestTask = RequestDisconnectAsync();

            if (Status == ClientStatus.Initialized)
                disconnectCompletion = BeginDisconnect();
        }

        await requestTask.ConfigureAwait(false);

        return disconnectCompletion == null
            ? null
            : await DisconnectCoreFlowAsync(isAfterFailedConnect, disconnectCompletion).ConfigureAwait(false);
    }

    // Enters the Disconnecting status. Requires the lock, held since the status was read.
    private TaskCompletionSource BeginDisconnect()
    {
        TaskCompletionSource disconnectCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Status = ClientStatus.Disconnecting;
        _disconnectTask = disconnectCompletion.Task;
        AbortReconnection();

        return disconnectCompletion;
    }

    // Requires the Disconnecting status, entered via BeginDisconnect. If the connection is lost, a failure doesn't prevent the disconnection
    // from completing: it's logged and returned, for whoever requested the disconnection to know. The client would otherwise connect again
    // by itself or, once its connection loop is stopped, stay initialized without a connection.
    private async ValueTask<Exception?> DisconnectCoreFlowAsync(bool isAfterFailedConnect, TaskCompletionSource disconnectCompletion)
    {
        try
        {
            _logger.LogBrokerClientDisconnecting(this);

            List<Exception> failures = [];

            await InvokeAndTolerateIfConnectionIsLostAsync(() => Disconnecting.InvokeAsync(this), failures).ConfigureAwait(false);
            await InvokeAndTolerateIfConnectionIsLostAsync(InvokeDisconnectingCallbacksAsync, failures).ConfigureAwait(false);
            await InvokeAndTolerateIfConnectionIsLostAsync(DisconnectCoreAsync, failures).ConfigureAwait(false);
            await InvokeAndTolerateIfConnectionIsLostAsync(() => Disconnected.InvokeAsync(this), failures).ConfigureAwait(false);

            _isDisconnectPending = 0;
            Status = ClientStatus.Disconnected;

            _logger.LogBrokerClientDisconnected(this);

            return failures.Count > 1 ? new AggregateException(failures) : failures.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _logger.LogBrokerClientDisconnectError(this, ex);

            // The client might still be connected (e.g. with its connection loops running): it stays initialized until it's
            // successfully disconnected, which the next connect does first if a connect failed
            if (isAfterFailedConnect)
                _isDisconnectPending = 1;

            Status = ClientStatus.Initialized;
            throw;
        }
        finally
        {
            disconnectCompletion.SetResult();
        }
    }

    // Adds the exception thrown by the function to the failures, instead of rethrowing it, if the connection is lost
    private async ValueTask InvokeAndTolerateIfConnectionIsLostAsync(Func<ValueTask> function, List<Exception> failures)
    {
        try
        {
            await function.Invoke().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionLost)
        {
            _logger.LogBrokerClientDisconnectError(this, ex);
            failures.Add(ex);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged by DisconnectAsync")]
    private async ValueTask DisconnectAfterFailedConnectAsync(int connectionId)
    {
        try
        {
            // Not canceling the reconnection, since the failed connect can be retried, and not disconnecting once another connect started
            await DisconnectAsync(true, true, connectionId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connect failure is the one to be rethrown
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged by DisconnectCoreFlowAsync")]
    private async ValueTask DisconnectRequestedWhileConnectingAsync(TaskCompletionSource disconnectCompletion)
    {
        try
        {
            // Like after a failed connect, a failed disconnect leaves the client to be disconnected before connecting again
            await DisconnectCoreFlowAsync(isAfterFailedConnect: true, disconnectCompletion).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connect succeeded and the disconnect requester already returned: the client is left initialized, to be disconnected
            // by the next connect, disconnect or disposal
        }
    }

    // The token source is canceled under the lock, while its callbacks (the retry delay of TryReconnectAsync) run asynchronously
    private Task RequestDisconnectAsync()
    {
        lock (ConnectionLock)
        {
            // The disposed token source was canceled before
            return _disconnectCancellationTokenSource.IsCancellationRequested
                ? Task.CompletedTask
                : _disconnectCancellationTokenSource.CancelAsync();
        }
    }

    // Waits for the ongoing connect, which the requested disconnect stops right after ConnectCoreAsync, and for the ongoing disconnect
    // of another flow, which leaves the client initialized if it fails. Then disconnects the client if still initialized, not to leave
    // it connecting or connected, and disposes the token source only when no connect can use it anymore.
    private async ValueTask DisposeClientAsync()
    {
        lock (ConnectionLock)
        {
            _isDisposed = true;
        }

        await RequestDisconnectAsync().ConfigureAwait(false);

        while (true)
        {
            Task ongoingFlowsTask;

            lock (ConnectionLock)
            {
                if (Status == ClientStatus.Disconnected && _connectTask.IsCompleted && _disconnectTask.IsCompleted)
                {
                    _disconnectCancellationTokenSource.Dispose();
                    return;
                }

                ongoingFlowsTask = Task.WhenAll(_connectTask, _disconnectTask);
            }

            await ongoingFlowsTask.ConfigureAwait(false);
            ThrowIfFailed(await DisconnectAsync(true).ConfigureAwait(false));
        }
    }

    // Completes the disconnection already begun, if the client was connected, and connects the client
    private async ValueTask ReconnectCoreFlowAsync(TaskCompletionSource? disconnectCompletion)
    {
        bool mustRetry;

        do
        {
            (mustRetry, disconnectCompletion) = await TryReconnectAsync(disconnectCompletion).ConfigureAwait(false);
        }
        while (mustRetry);
    }

    // Returns whether it must be tried again, and the disconnection already begun for the next attempt, if the client is still connected
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged")]
    private async ValueTask<(bool MustRetry, TaskCompletionSource? DisconnectCompletion)> TryReconnectAsync(
        TaskCompletionSource? disconnectCompletion)
    {
        // The id of the last connect before this attempt, to recognize the connects started since
        int connectionIdBeforeAttempt;

        lock (ConnectionLock)
        {
            connectionIdBeforeAttempt = _connectionId;
        }

        try
        {
            if (disconnectCompletion != null)
                await DisconnectCoreFlowAsync(false, disconnectCompletion).ConfigureAwait(false);

            if (!_disconnectCancellationTokenSource.IsCancellationRequested)
                await ConnectAsync(isReconnecting: true, mustStartConsumer: false).ConfigureAwait(false);

            return (false, null);
        }
        catch (Exception ex)
        {
            CancellationToken disconnectCancellationToken;

            lock (ConnectionLock)
            {
                // Checked first, since the disposed token source was canceled before and its token can't be read anymore
                if (_disconnectCancellationTokenSource.IsCancellationRequested)
                    return (false, null);

                disconnectCancellationToken = _disconnectCancellationTokenSource.Token;
            }

            _logger.LogBrokerClientReconnectError(this, BrokerConstants.ConsumerReconnectRetryDelay, ex);

            // A disconnect during the delay stops the retries, as when it happens during the connect
            await _timeProvider.DelayAsync(BrokerConstants.ConsumerReconnectRetryDelay, disconnectCancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            lock (ConnectionLock)
            {
                // A connect started since the attempt began (e.g. a ConnectAsync) stops the retries as well, unless it failed too, like the
                // attempt's own: the client is then disconnected, or left initialized to be disconnected before connecting again if its
                // cleanup failed as well
                bool isConnectedByOther =
                    _connectionId != connectionIdBeforeAttempt && Status != ClientStatus.Disconnected && _isDisconnectPending == 0;

                // The pending stop goes on and disconnects the client
                bool isStopPending = ConsumerState.PendingRequest == ConsumerLifecycleState.Request.Stop;

                if (disconnectCancellationToken.IsCancellationRequested || isConnectedByOther || isStopPending)
                    return (false, null);

                // Begun here for the disconnection not to end a connection established after this check
                return (true, Status == ClientStatus.Initialized ? BeginDisconnect() : null);
            }
        }
    }

    private bool TryChangeStatus(ClientStatus fromStatus, ClientStatus toStatus) =>
        Interlocked.CompareExchange(ref _status, (int)toStatus, (int)fromStatus) == (int)fromStatus;
}
