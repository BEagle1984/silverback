// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

internal sealed class BrokerClientsConnector : IBrokerClientsConnector, IDisposable
{
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly BrokerClientCollection _brokerClients;

    private readonly BrokerClientsBootstrapper _brokerClientsBootstrapper;

    private readonly BrokerClientConnectionOptions _clientConnectionOptions;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly ConsumerCollection _consumers;

    private readonly TimeProvider _timeProvider;

    private readonly ISilverbackLogger<BrokerClientsConnectorService> _logger;

    // Orders the requests to the clients. It's taken before the lock of a client, and never held while waiting.
    private readonly System.Threading.Lock _lock = new();

    // Held only by the initialization and while the IBrokerClientsConnectedCallbacks are running. They can be producing: a disconnect waits
    // for them.
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Can be released after the disposal, and there's nothing to dispose unless its wait handle is used")]
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    // Ends the waits of the connects, and is replaced each time it's canceled
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Still used by the ending waits, and it has neither a timer nor a wait handle")]
    private CancellationTokenSource _waitsTokenSource = new();

    // Completes when the clients have accepted all the disconnects requested so far: a later connect follows them
    private Task _disconnectsAcceptedTask = Task.CompletedTask;

    private bool _isInitialized;

    private bool _areCallbacksDue = true;

    private bool _isShuttingDown;

    private bool _isDisposed;

    public BrokerClientsConnector(
        BrokerClientCollection brokerClients,
        BrokerClientsBootstrapper brokerClientsBootstrapper,
        BrokerClientConnectionOptions clientConnectionOptions,
        ConsumerCollection consumers,
        TimeProvider timeProvider,
        ISilverbackLogger<BrokerClientsConnectorService> logger)
    {
        _brokerClients = Check.NotNull(brokerClients);
        _brokerClientsBootstrapper = Check.NotNull(brokerClientsBootstrapper);
        _clientConnectionOptions = Check.NotNull(clientConnectionOptions);
        _consumers = Check.NotNull(consumers);
        _timeProvider = Check.NotNull(timeProvider);
        _logger = Check.NotNull(logger);
    }

    /// <inheritdoc cref="IBrokerClientsConnector.InitializeAsync" />
    public ValueTask InitializeAsync() => new(InitializeCoreAsync(CancellationToken.None));

    /// <inheritdoc cref="IBrokerClientsConnector.ConnectAsync" />
    public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        bool isInside = LifecycleCallScope.IsInsideAny;
        Task disconnectsAcceptedTask;
        CancellationToken waitsToken;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            if (_isShuttingDown)
                return;

            disconnectsAcceptedTask = _disconnectsAcceptedTask;
            waitsToken = _waitsTokenSource.Token;
        }

        if (isInside && !disconnectsAcceptedTask.IsCompleted)
        {
            // The disconnect can be waiting for the calling code
            DetachedTask.RunAsync(() => ConnectCoreAsync(disconnectsAcceptedTask, false, waitsToken, cancellationToken)).FireAndForget();
            return;
        }

        await ConnectCoreAsync(disconnectsAcceptedTask, isInside, waitsToken, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="IBrokerClientsConnector.StopConsumersAsync" />
    public async ValueTask StopConsumersAsync()
    {
        _logger.LogStoppingAllConsumers();
        await _consumers.StopAllAsync().ConfigureAwait(false);
        _logger.LogAllConsumersStopped();
    }

    /// <inheritdoc cref="IBrokerClientsConnector.DisconnectAsync" />
    public ValueTask DisconnectAsync() => DisconnectCoreAsync(isShutdown: false);

    /// <summary>
    ///     Disconnects all the producers and consumers because the host is shutting down. In the meantime they can't be connected again.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    public ValueTask ShutdownAsync() => DisconnectCoreAsync(isShutdown: true);

    /// <summary>
    ///     Ends the ongoing calls to <see cref="ConnectAsync" /> without waiting for the clients to be connected, unless they are already
    ///     invoking the <see cref="IBrokerClientsConnectedCallback" />. It doesn't disconnect any client.
    /// </summary>
    public void StopWaitingForConnects()
    {
        lock (_lock)
        {
            _waitsTokenSource.CancelAsync().FireAndForget();
            _waitsTokenSource = new CancellationTokenSource();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _isDisposed = true;
            StopWaitingForConnects();
        }
    }

    // The clients log the failures, and the returned task can be left behind
    private static Task AwaitAllAsync(IEnumerable<AcceptedCall> calls)
    {
        Task task = calls.Select(call => new ValueTask(call.Completion)).AwaitAllAsync().AsTask();
        task.IgnoreFailure();

        return task;
    }

    private async Task InitializeCoreAsync(CancellationToken waitToken)
    {
        // Without waiting for the callbacks that are running
        if (IsInitialized())
            return;

        await _semaphore.WaitAsync(waitToken).ConfigureAwait(false);

        try
        {
            if (IsInitialized())
                return;

            try
            {
                await _brokerClientsBootstrapper.InitializeAllAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    _isInitialized = true;
                }
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private bool IsInitialized()
    {
        lock (_lock)
        {
            return _isInitialized;
        }
    }

    private async Task ConnectCoreAsync(
        Task disconnectsAcceptedTask,
        bool isInside,
        CancellationToken waitsToken,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(waitsToken, cancellationToken);

        try
        {
            await disconnectsAcceptedTask.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
            await InitializeCoreAsync(linkedTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == linkedTokenSource.Token)
        {
            // Which one was canceled is checked below
        }

        IReadOnlyCollection<AcceptedCall> connects;

        lock (_lock)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (waitsToken.IsCancellationRequested)
                return;

            connects = _brokerClients.AcceptConnects(isRetry: false);
            _areCallbacksDue |= connects.Any(connect => !connect.WasConnected);
        }

        if (!isInside)
        {
            await CompleteConnectsAsync(connects, waitsToken, cancellationToken).ConfigureAwait(false);
            return;
        }

        DetachedTask.RunAsync(() => CompleteConnectsAsync(connects, waitsToken, cancellationToken)).FireAndForget();

        // The failures are logged and the connects repeated in the background
        await AwaitAllAsync(connects.Where(connect => connect.CanWait))
            .WaitAsync(waitsToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // Once the connects are accepted, the token of the caller only prevents them from being repeated
    private async Task CompleteConnectsAsync(
        IReadOnlyCollection<AcceptedCall> connects,
        CancellationToken waitsToken,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(waitsToken, cancellationToken);

        while (!await TryCompleteConnectsAsync(connects, waitsToken).ConfigureAwait(false) && _clientConnectionOptions.RetryOnFailure)
        {
            await _timeProvider.DelayAsync(_clientConnectionOptions.RetryInterval, linkedTokenSource.Token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            lock (_lock)
            {
                if (waitsToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                    return;

                connects = _brokerClients.AcceptConnects(isRetry: true);
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task<bool> TryCompleteConnectsAsync(IReadOnlyCollection<AcceptedCall> connects, CancellationToken waitsToken)
    {
        try
        {
            await AwaitAllAsync(connects).WaitAsync(waitsToken).ConfigureAwait(false);

            return await TryInvokeCallbacksIfDueAsync(waitsToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == waitsToken)
        {
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogBrokerClientsInitializationError(ex);

            return false;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task<bool> TryInvokeCallbacksIfDueAsync(CancellationToken waitsToken)
    {
        await _semaphore.WaitAsync(waitsToken).ConfigureAwait(false);

        try
        {
            lock (_lock)
            {
                if (waitsToken.IsCancellationRequested || !_areCallbacksDue)
                    return true;

                // Before invoking them, since a client can be disconnected and connected again in the meantime
                _areCallbacksDue = false;
            }

            await _brokerClientsBootstrapper.InvokeClientsConnectedCallbacksAsync(waitsToken).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _areCallbacksDue = true;
            }

            // Before releasing the semaphore: a disconnect that waits for the callbacks returns only once their failure is logged
            _logger.LogBrokerClientsInitializationError(ex);

            return false;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async ValueTask DisconnectCoreAsync(bool isShutdown)
    {
        // No further message must be processed, even if the clients aren't disconnected yet
        if (ChannelIncarnation.Current is { Dead.IsCompleted: false } callingProcessing)
            callingProcessing.CancelProcessing();

        TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            _isShuttingDown |= isShutdown;
            _disconnectsAcceptedTask = Task.WhenAll(_disconnectsAcceptedTask, accepted.Task);
            StopWaitingForConnects();
        }

        Task semaphoreTask = _semaphore.WaitAsync();

        if (!semaphoreTask.IsCompleted && LifecycleCallScope.IsInsideAny)
        {
            // The initialization or the callbacks can be waiting for the calling code
            DetachedTask.RunAsync(() => DisconnectClientsAsync(semaphoreTask, accepted, isShutdown)).IgnoreFailure();
            return;
        }

        await DisconnectClientsAsync(semaphoreTask, accepted, isShutdown).ConfigureAwait(false);
    }

    private async Task DisconnectClientsAsync(Task semaphoreTask, TaskCompletionSource accepted, bool isShutdown)
    {
        // The callbacks that are running must complete, but no other one begins
        await semaphoreTask.ConfigureAwait(false);
        _semaphore.Release();

        _logger.LogDisconnectingAllClients();
        IReadOnlyCollection<AcceptedCall> disconnects;

        lock (_lock)
        {
            _areCallbacksDue = true;
            disconnects = _brokerClients.AcceptDisconnects(isShutdown);
            accepted.SetResult();
        }

        Task completeTask = CompleteDisconnectsAsync(disconnects, isShutdown);

        if (disconnects.All(disconnect => disconnect.CanWait))
        {
            await completeTask.ConfigureAwait(false);
            return;
        }

        completeTask.IgnoreFailure();
        await AwaitAllAsync(disconnects.Where(disconnect => disconnect.CanWait)).ConfigureAwait(false);
    }

    private async Task CompleteDisconnectsAsync(IReadOnlyCollection<AcceptedCall> disconnects, bool isShutdown)
    {
        try
        {
            await AwaitAllAsync(disconnects).ConfigureAwait(false);
            _logger.LogAllClientsDisconnected();
        }
        finally
        {
            if (isShutdown)
            {
                lock (_lock)
                {
                    _isShuttingDown = false;
                    _brokerClients.AllowConnects();
                }
            }
        }
    }
}
