// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <inheritdoc cref="IBrokerClient" />
public abstract class BrokerClient : IBrokerClient
{
    private readonly ISilverbackLogger _logger;

    private CancellationTokenSource _disconnectCancellationTokenSource = new();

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
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    protected BrokerClient(string name, ISilverbackLogger logger)
    {
        Name = Check.NotNullOrEmpty(name);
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

    // A failed connect left the client initialized but still to be disconnected and connected again
    internal bool IsDisconnectPending => _isDisconnectPending == 1;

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
    public async ValueTask ConnectAsync()
    {
        // A failed connect whose disconnection failed as well left the client initialized: disconnect it first, without canceling
        // the reconnection, since the connect follows. The flag isn't cleared here: a concurrent disconnect may hold the status and fail.
        if (_isDisconnectPending == 1)
        {
            bool wasDisconnectRequested = _disconnectCancellationTokenSource.IsCancellationRequested;

            await DisconnectAsync(true, true).ConfigureAwait(false);

            // A disconnect requested meanwhile (e.g. by the Disconnecting handlers stopping after a fatal error) cancels the connect,
            // like in TryReconnectAsync
            if (!wasDisconnectRequested && _disconnectCancellationTokenSource.IsCancellationRequested)
                return;
        }

        if (!TryChangeStatus(ClientStatus.Disconnected, ClientStatus.Initializing))
            return;

        int connectionId = Interlocked.Increment(ref _connectionId);
        bool isStatusInitialized = false;

        try
        {
            _logger.LogBrokerClientInitializing(this);

            await Initializing.InvokeAsync(this).ConfigureAwait(false);

            if (_disconnectCancellationTokenSource.IsCancellationRequested)
            {
                _disconnectCancellationTokenSource.Dispose();
                _disconnectCancellationTokenSource = new CancellationTokenSource();
            }

            await ConnectCoreAsync().ConfigureAwait(false);

            // Set before raising the event: its handlers start consuming and can take arbitrarily long, while the messages being
            // processed already need a fully working client (e.g. to commit or to disconnect after a fatal error)
            Status = ClientStatus.Initialized;
            isStatusInitialized = true;

            await Initialized.InvokeAsync(this).ConfigureAwait(false);

            _logger.LogBrokerClientInitialized(this);
        }
        catch (Exception ex)
        {
            _logger.LogBrokerClientInitializeError(this, ex);

            // Nothing else changes the status while initializing. After that the client is really connected, unless a concurrent
            // disconnect or reconnect already took over.
            if (!isStatusInitialized)
                Status = ClientStatus.Disconnected;
            else if (connectionId == _connectionId)
                await DisconnectAfterFailedConnectAsync().ConfigureAwait(false);

            throw;
        }
    }

    /// <inheritdoc cref="IBrokerClient.DisconnectAsync" />
    public ValueTask DisconnectAsync() => DisconnectAsync(false);

    /// <inheritdoc cref="IBrokerClient.ReconnectAsync" />
    public async ValueTask ReconnectAsync()
    {
        // Clear trace context to avoid the consume loop to be tracked under the current
        // message traceId
        Activity.Current = null;

        while (!await TryReconnectAsync().ConfigureAwait(false))
        {
            // Just keep looping until it reconnects
        }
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

        DisconnectAsync().SafeWait();

        _disconnectCancellationTokenSource.Dispose();
    }

    /// <inheritdoc cref="IAsyncDisposable.DisposeAsync" />
    protected virtual async ValueTask DisposeCoreAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);

        _disconnectCancellationTokenSource.Dispose();
    }

    /// <summary>
    ///     Called when <see cref="ConnectAsync" /> is called to initialize the client.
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

    private async ValueTask DisconnectAsync(bool isRestarting, bool isAfterFailedConnect = false)
    {
        if (!isRestarting && !_disconnectCancellationTokenSource.IsCancellationRequested)
            await _disconnectCancellationTokenSource.CancelAsync().ConfigureAwait(false);

        // A concurrent or reentrant call returns without waiting for the ongoing disconnect, which would deadlock when called
        // from the Disconnecting handlers or from code they wait for
        if (!TryChangeStatus(ClientStatus.Initialized, ClientStatus.Disconnecting))
            return;

        try
        {
            _logger.LogBrokerClientDisconnecting(this);

            await Disconnecting.InvokeAsync(this).ConfigureAwait(false);

            await DisconnectCoreAsync().ConfigureAwait(false);

            await Disconnected.InvokeAsync(this).ConfigureAwait(false);
            _isDisconnectPending = 0;
            Status = ClientStatus.Disconnected;

            _logger.LogBrokerClientDisconnected(this);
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
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged by DisconnectAsync")]
    private async ValueTask DisconnectAfterFailedConnectAsync()
    {
        try
        {
            // Not canceling the reconnection, since the failed connect can be retried
            await DisconnectAsync(true, true).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connect failure is the one to be rethrown
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged")]
    private async ValueTask<bool> TryReconnectAsync()
    {
        try
        {
            await DisconnectAsync(true).ConfigureAwait(false);

            if (_disconnectCancellationTokenSource.Token.IsCancellationRequested)
                return true;

            await ConnectAsync().ConfigureAwait(false);

            return true;
        }
        catch (Exception ex)
        {
            if (_disconnectCancellationTokenSource.Token.IsCancellationRequested)
                return true;

            _logger.LogBrokerClientReconnectError(this, BrokerConstants.ConsumerReconnectRetryDelay, ex);

            CancellationToken disconnectCancellationToken = _disconnectCancellationTokenSource.Token;

            // A disconnect during the delay stops the retries, as when it happens during the connect
            await Task.Delay(BrokerConstants.ConsumerReconnectRetryDelay, disconnectCancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            return disconnectCancellationToken.IsCancellationRequested;
        }
    }

    private bool TryChangeStatus(ClientStatus fromStatus, ClientStatus toStatus) =>
        Interlocked.CompareExchange(ref _status, (int)toStatus, (int)fromStatus) == (int)fromStatus;
}
