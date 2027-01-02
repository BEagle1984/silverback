// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Internal;
using MQTTnet.Packets;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

internal sealed class MqttClientWrapper : BrokerClient, IMqttClientWrapper
{
    private const int ConnectionCheckDelayMilliseconds = 5000;

    private static readonly TimeSpan ConnectionMonitorInterval = TimeSpan.FromMilliseconds(500);

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly IMqttClient _mqttClient;

    private readonly IBrokerClientCallbacksInvoker _brokerClientCallbacksInvoker;

    private readonly TimeProvider _timeProvider;

    private readonly ISilverbackLogger _logger;

    private readonly MqttTopicFilter[] _subscribedTopicsFilters;

    // Serializes the native connect of the connection loops with the native disconnect. MQTTnet doesn't check the token anymore once
    // it received the CONNACK: without waiting for the connect, the disconnect could miss the session it establishes.
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "No wait handle is used, and the connection loops can outlive the disposal")]
    private readonly SemaphoreSlim _nativeConnectionSemaphore = new(1, 1);

    private Channel<QueuedMessage> _publishQueueChannel = Channel.CreateUnbounded<QueuedMessage>();

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Disposed by DisconnectCoreAsync, which the disposal calls")]
    private CancellationTokenSource? _connectCancellationTokenSource;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Disposed by DisconnectCoreAsync, which the disposal calls")]
    private CancellationTokenSource? _publishCancellationTokenSource;

    private Task _publishTask = Task.CompletedTask;

    private Task _connectionLoopTask = Task.CompletedTask;

    // The last invocation of the Disconnected handlers after a lost connection, which waits for the previous ones and never fails. Changed
    // only by the connection loop, and the loops of the client don't overlap.
    private Task _lossHandlersTask = Task.CompletedTask;

    private bool _pendingReconnect;

    // The number of the session opened by the last attempt to connect. Changed only while holding the native connection semaphore and the
    // connection lock.
    private int _sessionNumber;

    // Guarded by the connection lock: the connection of the last session can't be used anymore
    private bool _isConnectionBroken;

    // Guarded by the connection lock: cancels the last attempt to establish a lost connection again
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "No timer or wait handle is used, and it can be canceled after the attempt")]
    private CancellationTokenSource? _recoveryCancellationTokenSource;

    public MqttClientWrapper(
        string name,
        IMqttClient mqttClient,
        MqttClientConfiguration configuration,
        IBrokerClientCallbacksInvoker brokerClientCallbacksInvoker,
        TimeProvider timeProvider,
        ISilverbackLogger logger)
        : base(name, timeProvider, logger)
    {
        Configuration = Check.NotNull(configuration);
        _mqttClient = Check.NotNull(mqttClient);
        _brokerClientCallbacksInvoker = Check.NotNull(brokerClientCallbacksInvoker);
        _timeProvider = Check.NotNull(timeProvider);
        _logger = Check.NotNull(logger);

        _subscribedTopicsFilters =
        [
            .. Configuration.ConsumerEndpoints.SelectMany(endpoint => endpoint.Topics.Select(topic =>
                new MqttTopicFilterBuilder()
                    .WithTopic(topic)
                    .WithQualityOfServiceLevel(endpoint.QualityOfServiceLevel)
                    .Build()))
        ];
        SubscribedTopicsFilters = _subscribedTopicsFilters;

        _mqttClient.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;
        _mqttClient.ConnectingAsync += OnConnectingAsync;
    }

    // Excludes the topic filters rejected by the broker at the last subscription
    public IReadOnlyCollection<MqttTopicFilter> SubscribedTopicsFilters { get; private set; }

    public MqttClientConfiguration Configuration { get; }

    public AsyncEvent<BrokerClient> Connected { get; } = new();

    public AsyncEvent<BrokerClient> Subscribed { get; } = new();

    public AsyncEvent<BrokerClient> ConnectionClosing { get; } = new();

    public AsyncEvent<int> SessionOpening { get; } = new();

    public AsyncEvent<int> ConnectionLost { get; } = new();

    public AsyncEvent<MqttApplicationMessageReceivedEventArgs> MessageReceived { get; } = new();

    public bool IsConnected => _mqttClient.IsConnected;

    public void Produce(
        byte[]? content,
        IReadOnlyCollection<MessageHeader>? headers,
        MqttProducerEndpoint endpoint,
        Action<IBrokerMessageIdentifier?> onSuccess,
        Action<Exception> onError)
    {
        if (!_publishQueueChannel.Writer.TryWrite(new QueuedMessage(content, headers, endpoint, onSuccess, onError)))
            onError.Invoke(new ProduceException("Cannot produce because the MQTT client is disconnecting or disconnected."));
    }

    public async Task SubscribeAsync()
    {
        if (_subscribedTopicsFilters.Length == 0)
            return;

        // MQTTnet applies the configured timeout only when the token cannot be canceled
        MqttClientSubscribeResult result = await _mqttClient.SubscribeAsync(
                new MqttClientSubscribeOptions
                {
                    TopicFilters = [.. _subscribedTopicsFilters]
                },
                CancellationToken.None)
            .ConfigureAwait(false);

        // The broker rejects the single topic filters (e.g. if not authorized) through the result codes, without failing
        List<MqttClientSubscribeResultItem> rejectedItems =
            [.. result.Items.Where(item => item.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2)];

        rejectedItems.ForEach(item => _logger.LogSubscriptionRejected(item.TopicFilter.Topic, item.ResultCode, this));

        SubscribedTopicsFilters =
        [
            .. _subscribedTopicsFilters.Where(topicFilter => !rejectedItems.Exists(item => item.TopicFilter.Topic == topicFilter.Topic))
        ];
    }

    public async Task UnsubscribeAsync()
    {
        IReadOnlyCollection<MqttTopicFilter> topicFilters = SubscribedTopicsFilters;

        if (topicFilters.Count == 0)
            return;

        // The disconnect waits for the unsubscription: bound it explicitly, rather than relying on the IMqttClient implementation to
        // apply the configured timeout
        using CancellationTokenSource timeoutCancellationTokenSource = new(Configuration.Timeout);

        MqttClientUnsubscribeResult result = await _mqttClient.UnsubscribeAsync(
                new MqttClientUnsubscribeOptions
                {
                    TopicFilters = [.. topicFilters.Select(filter => filter.Topic)]
                },
                timeoutCancellationTokenSource.Token)
            .ConfigureAwait(false);

        // The broker rejects the single topic filters through the result codes, without failing
        foreach (MqttClientUnsubscribeResultItem item in result.Items.Where(
                     item => item.ResultCode is not (MqttClientUnsubscribeResultCode.Success or MqttClientUnsubscribeResultCode.NoSubscriptionExisted)))
        {
            _logger.LogUnsubscriptionRejected(item.TopicFilter, item.ResultCode, this);
        }
    }

    public void CloseBrokenConnection(int sessionNumber)
    {
        // Before returning, for no message to be published through the connection until it's closed
        lock (ConnectionLock)
        {
            if (_sessionNumber != sessionNumber)
                return;

            _isConnectionBroken = true;
        }

        DetachedTask.RunAsync(() => CloseBrokenConnectionCoreAsync(sessionNumber)).FireAndForget();
    }

    protected override ValueTask ConnectCoreAsync()
    {
        _connectCancellationTokenSource = new CancellationTokenSource();
        _publishCancellationTokenSource = new CancellationTokenSource();

        if (_publishQueueChannel.Reader.Completion.IsCompleted)
            _publishQueueChannel = Channel.CreateUnbounded<QueuedMessage>();

        CancellationToken connectionCancellationToken = _connectCancellationTokenSource.Token;
        CancellationToken publishCancellationToken = _publishCancellationTokenSource.Token;
        ChannelReader<QueuedMessage> reader = _publishQueueChannel.Reader;

        // Owned by these loops, which end when the client is disconnected: connecting it again starts new ones
        ConnectionState connection = new();

        // The loops outlive the caller: they must not inherit its async context, or its activity and the objects stored in its
        // SilverbackContext would leak into the connection callbacks and the produce callbacks
        using (ExecutionContext.SuppressFlow())
        {
            _connectionLoopTask = Task.Run(
                () => ConnectAndKeepConnectionAliveAsync(connection, connectionCancellationToken),
                CancellationToken.None);
            _publishTask = Task.Run(
                () => ProcessPublishQueueAsync(reader, connection, connectionCancellationToken, publishCancellationToken),
                CancellationToken.None);
        }

        return default;
    }

    protected override async ValueTask DisconnectCoreAsync()
    {
        await StopConnectionLoopsAsync().ConfigureAwait(false);

        // The connection loop is canceled: its native connect, if any, ends promptly, and no other one starts afterward
        await _nativeConnectionSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            await CloseConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            _nativeConnectionSemaphore.Release();

            // After the connection is closed, which ends the native calls that the loop can be waiting for
            await _connectionLoopTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // The callbacks of the canceled token don't run under the connection lock, which the caller holds
    private protected override void AbortConnectionRecovery() => _recoveryCancellationTokenSource?.CancelAsync().FireAndForget();

    // The invoker stops at the first failure, but the client is disconnected anyway: the failures are kept from it, for all the callbacks
    // to be invoked
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged and rethrown")]
    private protected override async ValueTask InvokeDisconnectingCallbacksAsync()
    {
        List<Exception> failures = [];
        MqttClientDisconnectingCallbackContext context = new(new MqttClientInfo(Name, Configuration));

        await _brokerClientCallbacksInvoker.InvokeAsync<IMqttClientDisconnectingCallback>(async callback =>
        {
            try
            {
                await callback.OnClientDisconnectingAsync(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                BrokerClientCallbackInvocationException invocationException =
                    new("An exception has been thrown by the callback. See inner exception for details.", ex);

                _logger.LogCallbackError(invocationException);
                failures.Add(invocationException);
            }
        }).ConfigureAwait(false);

        if (failures.Count > 0)
            throw new AggregateException(failures);
    }

    private async ValueTask StopConnectionLoopsAsync()
    {
        // Stop accepting messages before connection cancellation can yield
        _publishQueueChannel.Writer.TryComplete();

        // A failing cancellation callback of the native client doesn't keep the loops from stopping
        if (_connectCancellationTokenSource != null)
            await _connectCancellationTokenSource.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // Allow pending publishes to finish before disconnecting the transport
        _publishCancellationTokenSource?.CancelAfter(Configuration.Timeout);
        await _publishTask.ConfigureAwait(false);

        _connectCancellationTokenSource?.Dispose();
        _connectCancellationTokenSource = null;

        _publishCancellationTokenSource?.Dispose();
        _publishCancellationTokenSource = null;
    }

    // Requires the native connection semaphore, for no session to be opened after the handlers closed the current one. The native client
    // waits for the messages being received before disconnecting, which the handlers release: all of them are invoked, also if one fails.
    // It's disconnected then too, since nothing can be received anymore through the connection.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Rethrown after disconnecting")]
    private async Task CloseConnectionAsync()
    {
        List<Exception> failures = [];

        try
        {
            await ConnectionClosing.InvokeAllDespiteFailuresAsync(this).ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            failures.AddRange(ex.InnerExceptions);
        }

        try
        {
            await UnsubscribeBeforeDisconnectingAsync().ConfigureAwait(false);

            if (_mqttClient.IsConnected)
                await _mqttClient.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failures.Add(ex);
        }

        if (failures.Count > 0)
            throw new AggregateException(failures);
    }

    // A broker can route a message to a disconnecting member of a shared subscription and drop it silently once the session ends
    // (e.g. EMQX). Unsubscribing first removes the client from the share groups while the connection is still alive: a message
    // routed to it in the meantime is still delivered and, left unacknowledged, it is redispatched when the session ends.
    // A persistent session instead keeps its subscriptions, for the broker to queue the messages until the client reconnects.
    // Without a shared subscription there is nothing to gain, since the messages of an ending session are discarded anyway.
    // When disconnecting right after connecting, the SUBSCRIBE still being sent by the connection loop can reach the broker after the
    // UNSUBSCRIBE: the client then disconnects while subscribed, as it would without unsubscribing.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task UnsubscribeBeforeDisconnectingAsync()
    {
        if (!_mqttClient.IsConnected ||
            Configuration.IsSessionPersistent ||
            !SubscribedTopicsFilters.Any(filter => ParsedTopic.TrySplitSharedSubscription(filter.Topic, out _, out _)))
        {
            return;
        }

        try
        {
            await UnsubscribeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The unsubscription is a best effort and must never prevent the disconnect
            _logger.LogUnsubscribeError(this, ex);
        }
    }

    // The connection loop finds the connection lost, and connects again
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task CloseBrokenConnectionCoreAsync(int sessionNumber)
    {
        await _nativeConnectionSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_sessionNumber == sessionNumber && _mqttClient.IsConnected)
                await _mqttClient.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogConnectError(this, ex);
        }
        finally
        {
            _nativeConnectionSemaphore.Release();
        }
    }

    private async Task ConnectAndKeepConnectionAliveAsync(ConnectionState connection, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!_mqttClient.IsConnected)
            {
                await TryConnectAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            else if (connection.PendingSetupStep != ConnectionState.SetupStep.Completed && Status == ClientStatus.Initialized)
            {
                await TrySetUpConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
            }

            await _timeProvider.DelayAsync(ConnectionMonitorInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task TryConnectAsync(ConnectionState connection, CancellationToken cancellationToken)
    {
        if (connection.Session is { } lostSession)
        {
            _logger.LogConnectionLost(this);

            // The disconnect closes the session and raises the Disconnected event itself
            if (cancellationToken.IsCancellationRequested)
                return;

            _pendingReconnect = true;
            connection.IsAwaitingHandlers = true;

            if (!lostSession.IsLossNoticed)
            {
                lostSession.IsLossNoticed = true;
                RaiseDisconnectedInBackground(connection, cancellationToken);
            }

            try
            {
                await InvokeInsideAsync(() => ConnectionLost.InvokeAsync(lostSession.Number)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogConnectError(this, ex);
                connection.IsFirstTry = false;
                return;
            }
            finally
            {
                connection.IsAwaitingHandlers = false;
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            connection.Session = null;
        }

        if (!await TryConnectClientAsync(connection, cancellationToken).ConfigureAwait(false) ||
            cancellationToken.IsCancellationRequested)
        {
            return;
        }

        connection.IsFirstTry = true;

        if (_pendingReconnect)
        {
            _pendingReconnect = false;
            _logger.LogReconnected(this);
        }

        connection.RestartSetup();
        await TrySetUpConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    // The connection is established again without waiting for the handlers. A loss noticed while an invocation is still waiting for its
    // turn shares it, for the invocations not to pile up behind a slow handler.
    private void RaiseDisconnectedInBackground(ConnectionState connection, CancellationToken cancellationToken)
    {
        if (!connection.TryQueueLossHandlers())
            return;

        Task previousHandlersTask = _lossHandlersTask;
        _lossHandlersTask = DetachedTask.RunAsync(() => InvokeDisconnectedHandlersAsync(previousHandlersTask, connection, cancellationToken));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task InvokeDisconnectedHandlersAsync(
        Task previousHandlersTask,
        ConnectionState connection,
        CancellationToken cancellationToken)
    {
        bool hadToWait = !previousHandlersTask.IsCompleted;
        await previousHandlersTask.ConfigureAwait(false);

        // Before invoking the handlers, for them to be invoked again after the losses noticed from now on
        connection.DequeueLossHandlers();

        // The disconnect raises the event itself. The status is checked before the token: a whole disconnect and connect in between could
        // go unnoticed otherwise.
        if (hadToWait && Status == ClientStatus.Disconnecting || cancellationToken.IsCancellationRequested)
            return;

        try
        {
            await Disconnected.InvokeAllDespiteFailuresAsync(this).ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            foreach (Exception failure in ex.InnerExceptions)
            {
                _logger.LogConnectError(this, failure);
            }
        }
    }

    // Runs the pending steps of the setup of the connection. A failed step is retried by the connection loop, while the steps that
    // succeeded don't run again, unless the connection is lost and then the whole setup runs again.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task TrySetUpConnectionAsync(ConnectionState connection, CancellationToken cancellationToken)
    {
        connection.IsAwaitingHandlers = true;

        try
        {
            if (connection.PendingSetupStep == ConnectionState.SetupStep.RaiseConnected)
            {
                await InvokeInsideAsync(() => Connected.InvokeAsync(this)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                connection.PendingSetupStep = ConnectionState.SetupStep.Subscribe;
            }

            if (connection.PendingSetupStep == ConnectionState.SetupStep.Subscribe)
            {
                await SubscribeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                connection.PendingSetupStep = ConnectionState.SetupStep.RaiseSubscribed;
            }

            // The consumers aren't reported as connected if the broker rejected all the topic filters
            if (SubscribedTopicsFilters.Count > 0 || _subscribedTopicsFilters.Length == 0)
                await InvokeInsideAsync(() => Subscribed.InvokeAsync(this)).ConfigureAwait(false);

            connection.PendingSetupStep = ConnectionState.SetupStep.Completed;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The client is being disconnected, nothing to report
            return;
        }
        catch (Exception ex)
        {
            // Like the connection, the setup is retried until it succeeds, logging only the first failure as a warning
            if (connection.IsFirstSetupTry)
                _logger.LogConnectError(this, ex);
            else
                _logger.LogConnectRetryError(this, ex);

            connection.IsFirstSetupTry = false;
            return;
        }
        finally
        {
            connection.IsAwaitingHandlers = false;
        }

        // Not awaited: a callback can publish through this client, which has to connect again first if the connection is lost in the
        // meantime. The Disconnected handlers of the earlier losses come first, for the callbacks to be the last to be notified.
        Task previousNotificationsTask = Task.WhenAll(_lossHandlersTask, connection.ConnectedCallbacks);
        Session session = connection.Session!;
        connection.ConnectedCallbacks = DetachedTask.RunAsync(
            () => InvokeConnectedCallbacksAsync(previousNotificationsTask, session, cancellationToken));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task InvokeConnectedCallbacksAsync(Task previousNotificationsTask, Session session, CancellationToken cancellationToken)
    {
        await previousNotificationsTask.ConfigureAwait(false);

        if (HasConnectionEnded())
            return;

        // The setup is complete: a failing callback is only logged and doesn't cause the setup to be retried
        try
        {
            MqttClientConnectedCallbackContext context = new(new MqttClientInfo(Name, Configuration));
            await _brokerClientCallbacksInvoker.InvokeAsync<IMqttClientConnectedCallback>(
                callback => HasConnectionEnded() ? Task.CompletedTask : callback.OnClientConnectedAsync(context)).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The client is being disconnected, nothing to report
        }
        catch (Exception ex)
        {
            _logger.LogConnectError(this, ex);
        }

        // The callbacks that haven't begun yet are invoked for the next connection instead. The order matters: a new connection, or a whole
        // disconnect and connect, in between the checks could go unnoticed otherwise.
        bool HasConnectionEnded() =>
            !_mqttClient.IsConnected ||
            session.IsLossNoticed ||
            Status == ClientStatus.Disconnecting ||
            cancellationToken.IsCancellationRequested;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task<bool> TryConnectClientAsync(ConnectionState connection, CancellationToken cancellationToken)
    {
        try
        {
            if (!await ConnectClientCoreAsync(connection, cancellationToken).ConfigureAwait(false))
                return false;

            // The client might briefly connect and then disconnect immediately (e.g., when connecting with
            // a clientId which is already in use) -> wait 5 seconds and test if we are connected for real
            // (Not very elegant, but we do this only for the real client, to avoid slowing down the tests)
            if (_mqttClient is MqttClient)
                await Task.Delay(ConnectionCheckDelayMilliseconds, cancellationToken).ConfigureAwait(false);

            if (!_mqttClient.IsConnected)
                throw new MqttConnectException("The call to ConnectAsync returned but the client is not connected.");

            return true;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested || MustNotConnectAgain(connection))
        {
            // The connection attempt was aborted because the client is being disconnected
            return false;
        }
        catch (Exception ex)
        {
            if (connection.IsFirstTry)
                _logger.LogConnectError(this, ex);
            else
                _logger.LogConnectRetryError(this, ex);

            connection.IsFirstTry = false;
            return false;
        }
    }

    // Whoever disconnects the client connects it again, if needed. A client that wasn't connected yet has no processing to wait for, and the
    // messages waiting for the connection can still be sent.
    private bool MustNotConnectAgain(ConnectionState connection) => connection.WasConnected && IsDisconnectOngoing;

    // Returns false, without connecting, if the lost connection must not be established again
    private async Task<bool> ConnectClientCoreAsync(ConnectionState connection, CancellationToken cancellationToken)
    {
        await _nativeConnectionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // The disconnect cancels the token before waiting for the semaphore: checked while holding it, so that either no session
            // is established or the disconnect finds it and disconnects it
            cancellationToken.ThrowIfCancellationRequested();

            // The disconnect cancels the token only after waiting for the processing, but aborts the attempt as soon as it's accepted
            if (!TryBeginConnectionAttempt(connection, out CancellationToken abortToken))
                return false;

            // MQTTnet applies the configured timeout only when the token cannot be canceled
            using CancellationTokenSource attemptCancellationTokenSource =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, abortToken);
            attemptCancellationTokenSource.CancelAfter(Configuration.Timeout);

            MqttClientConnectResult result = await _mqttClient.ConnectAsync(
                Configuration.GetMqttClientOptions(),
                attemptCancellationTokenSource.Token).ConfigureAwait(false);

            // A canceled attempt isn't reported as connected: the disconnect, waiting for the semaphore, disconnects its session
            cancellationToken.ThrowIfCancellationRequested();

            // MQTTnet doesn't fail if the broker rejects the connection, but there is no session that can be lost
            if (result.ResultCode == MqttClientConnectResultCode.Success)
            {
                connection.Session = new Session(_sessionNumber);
                connection.WasConnected = true;
            }

            return true;
        }
        finally
        {
            _nativeConnectionSemaphore.Release();
        }
    }

    // In a single section with the check, for a disconnect to either prevent the attempt or abort it
    private bool TryBeginConnectionAttempt(ConnectionState connection, out CancellationToken abortToken)
    {
        lock (ConnectionLock)
        {
            _recoveryCancellationTokenSource = connection.WasConnected ? new CancellationTokenSource() : null;
            abortToken = _recoveryCancellationTokenSource?.Token ?? CancellationToken.None;

            return !MustNotConnectAgain(connection);
        }
    }

    private bool IsConnectionBroken()
    {
        lock (ConnectionLock)
        {
            return _isConnectionBroken;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception forwarded")]
    private async Task ProcessPublishQueueAsync(
        ChannelReader<QueuedMessage> reader,
        ConnectionState connection,
        CancellationToken connectionCancellationToken,
        CancellationToken publishCancellationToken)
    {
        // Drain even after the flush timeout so every accepted message gets a result
        await foreach (QueuedMessage queuedMessage in reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                publishCancellationToken.ThrowIfCancellationRequested();
                await PublishToTopicAsync(queuedMessage, connection, connectionCancellationToken, publishCancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ProduceException produceException =
                    new("Error occurred producing the message. See inner exception for details.", ex);

                InvokeProduceCallback(queuedMessage.OnError, produceException);
                continue;
            }

            InvokeProduceCallback(queuedMessage.OnSuccess, null);
        }
    }

    // Like Confluent.Kafka with the delivery handler, report the exception thrown by a callback and keep publishing
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private void InvokeProduceCallback<TArgument>(Action<TArgument> callback, TArgument argument)
    {
        try
        {
            LifecycleCallScope.InvokeCallback(this, callback, argument);
        }
        catch (Exception ex)
        {
            _logger.LogProduceCallbackError(this, ex);
        }
    }

    private async Task PublishToTopicAsync(
        QueuedMessage queuedMessage,
        ConnectionState connection,
        CancellationToken connectionCancellationToken,
        CancellationToken publishCancellationToken)
    {
        MqttApplicationMessage mqttApplicationMessage = new()
        {
            Topic = queuedMessage.Endpoint.Topic,
            PayloadSegment = queuedMessage.Content ?? EmptyBuffer.ArraySegment,
            QualityOfServiceLevel = queuedMessage.Endpoint.Configuration.QualityOfServiceLevel,
            Retain = queuedMessage.Endpoint.Configuration.Retain,
            MessageExpiryInterval = queuedMessage.Endpoint.Configuration.MessageExpiryInterval
        };

        // The response topic, the correlation data and the user properties require MQTT 5
        if (Configuration.AreHeadersSupported)
        {
            mqttApplicationMessage.ResponseTopic = queuedMessage.Headers?.GetValue(MqttMessageHeaders.ResponseTopic);

            string? correlationData = queuedMessage.Headers?.GetValue(MqttMessageHeaders.CorrelationData);
            if (correlationData != null)
                mqttApplicationMessage.CorrelationData = Convert.FromBase64String(correlationData);

            mqttApplicationMessage.UserProperties = queuedMessage.Headers?.ToUserProperties(queuedMessage.Endpoint.Configuration.Chunk is { Size: < int.MaxValue });
        }

        while (!_mqttClient.IsConnected)
        {
            // Shutdown has stopped reconnecting, so waiting for a connection can no longer succeed
            connectionCancellationToken.ThrowIfCancellationRequested();

            // A subscriber or a handler may be waiting for this publish before the client can be connected again. The connection is checked
            // last, since it may have been established in the meantime.
            if ((connection.IsAwaitingHandlers || MustNotConnectAgain(connection)) && !_mqttClient.IsConnected)
            {
                throw new ProduceException(
                    "Cannot publish because the MQTT client isn't connected and is invoking the event handlers, stopping the processing or " +
                    "being disconnected.");
            }

            // Polled in real time, for the disconnect awaiting this publish to complete also while the clock of an injected TimeProvider is
            // frozen (the connection loop uses that clock to wait before connecting again)
            await Task.Delay(1, publishCancellationToken).ConfigureAwait(false);
        }

        if (IsConnectionBroken())
            throw new ProduceException("Cannot publish because an acknowledgment failed and the MQTT client is closing the connection.");

        MqttClientPublishResult? result = await _mqttClient.PublishAsync(mqttApplicationMessage, publishCancellationToken).ConfigureAwait(false);

        if (result.ReasonCode == MqttClientPublishReasonCode.Success)
            return;

        if (result.ReasonCode == MqttClientPublishReasonCode.NoMatchingSubscribers)
        {
            switch (queuedMessage.Endpoint.Configuration.NoMatchingSubscribersBehavior)
            {
                case NoMatchingSubscribersBehavior.LogWarning:
                    _logger.LogNoMatchingSubscribers(queuedMessage.Endpoint.Topic);
                    return;
                case NoMatchingSubscribersBehavior.Throw:
                    throw new MqttProduceException(
                        $"No matching subscribers found for the message produced to {queuedMessage.Endpoint.Topic}.",
                        result);
            }
        }
        else
        {
            throw new MqttProduceException(
                $"Error occurred producing the message to the MQTT broker ({result.ReasonCode}: '{result.ReasonString}'). See the Result property for details.",
                result);
        }
    }

    // Raised by the native client while connecting, once the messages of the previous connection have been handled
    private Task OnConnectingAsync(MqttClientConnectingEventArgs connectingEventArgs)
    {
        int sessionNumber;

        lock (ConnectionLock)
        {
            sessionNumber = ++_sessionNumber;
            _isConnectionBroken = false;
        }

        return SessionOpening.InvokeAsync(sessionNumber).AsTask();
    }

    private Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs messageReceivedEventArgs) =>
        MessageReceived.InvokeAsync(messageReceivedEventArgs).AsTask();

    // The state of the connection kept alive by a connection loop
    private sealed class ConnectionState
    {
        private int _areLossHandlersQueued;

        public enum SetupStep
        {
            Completed,

            RaiseConnected,

            Subscribe,

            RaiseSubscribed
        }

        // The session of the last connection, or null if the client wasn't connected yet or the loss of the connection was handled already
        public Session? Session { get; set; }

        // The loop can't connect again until the handlers of the lost or of the new connection return (or the topics are subscribed)
        public bool IsAwaitingHandlers { get; set; }

        // The callbacks of the last connection, which wait for the ones of the previous connection and never fail
        public Task ConnectedCallbacks { get; set; } = Task.CompletedTask;

        // The broker accepted a connection at least once
        public bool WasConnected { get; set; }

        // Only the first failure to connect is logged as a warning
        public bool IsFirstTry { get; set; } = true;

        // The next step to run, or Completed if the setup succeeded (or the client isn't connected yet)
        public SetupStep PendingSetupStep { get; set; }

        public bool IsFirstSetupTry { get; set; }

        public void RestartSetup()
        {
            PendingSetupStep = SetupStep.RaiseConnected;
            IsFirstSetupTry = true;
        }

        // Returns false if an invocation of the handlers is already waiting for its turn
        public bool TryQueueLossHandlers() => Interlocked.Exchange(ref _areLossHandlersQueued, 1) == 0;

        public void DequeueLossHandlers() => Interlocked.Exchange(ref _areLossHandlersQueued, 0);
    }

    // A session opened by a connection loop
    private sealed class Session
    {
        public Session(int number)
        {
            Number = number;
        }

        public int Number { get; }

        public bool IsLossNoticed { get; set; }
    }

    private sealed record QueuedMessage(
        byte[]? Content,
        IReadOnlyCollection<MessageHeader>? Headers,
        MqttProducerEndpoint Endpoint,
        Action<IBrokerMessageIdentifier?> OnSuccess,
        Action<Exception> OnError);
}
