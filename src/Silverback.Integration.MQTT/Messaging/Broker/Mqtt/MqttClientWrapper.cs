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
using MQTTnet.Exceptions;
using MQTTnet.Internal;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

internal sealed class MqttClientWrapper : BrokerClient, IMqttClientWrapper
{
    private const int ConnectionMonitorMillisecondsInterval = 500;

    private const int ConnectionCheckDelayMilliseconds = 5000;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly IMqttClient _mqttClient;

    private readonly IBrokerClientCallbacksInvoker _brokerClientCallbacksInvoker;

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

    private bool _mqttClientWasConnected;

    private bool _pendingReconnect;

    private bool _isHandlingConnectionLoss;

    public MqttClientWrapper(
        string name,
        IMqttClient mqttClient,
        MqttClientConfiguration configuration,
        IBrokerClientCallbacksInvoker brokerClientCallbacksInvoker,
        ISilverbackLogger logger)
        : base(name, logger)
    {
        Configuration = Check.NotNull(configuration);
        _mqttClient = Check.NotNull(mqttClient);
        _brokerClientCallbacksInvoker = Check.NotNull(brokerClientCallbacksInvoker);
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
        _mqttClient.DisconnectedAsync += OnNativeClientDisconnectedAsync;
    }

    // Excludes the topic filters rejected by the broker at the last subscription
    public IReadOnlyCollection<MqttTopicFilter> SubscribedTopicsFilters { get; private set; }

    public MqttClientConfiguration Configuration { get; }

    public AsyncEvent<BrokerClient> Connected { get; } = new();

    public AsyncEvent<BrokerClient> Subscribed { get; } = new();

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

    // Invoked by MQTTnet on its receive path, before it closes the connection. The broker never sends a DISCONNECT packet in response
    // to the client's.
    public void OnDisconnectPacketReceived(MqttDisconnectPacket disconnectPacket) =>
        LogConnectionLostReason(disconnectPacket.ReasonCode, disconnectPacket.ReasonString, null);

    protected override ValueTask ConnectCoreAsync()
    {
        _connectCancellationTokenSource = new CancellationTokenSource();
        _publishCancellationTokenSource = new CancellationTokenSource();

        if (_publishQueueChannel.Reader.Completion.IsCompleted)
            _publishQueueChannel = Channel.CreateUnbounded<QueuedMessage>();

        CancellationToken connectionCancellationToken = _connectCancellationTokenSource.Token;
        CancellationToken publishCancellationToken = _publishCancellationTokenSource.Token;
        ChannelReader<QueuedMessage> reader = _publishQueueChannel.Reader;

        // The loops outlive the caller: they must not inherit its async context, or its activity and the objects stored in its
        // SilverbackContext would leak into the connection callbacks and the produce callbacks
        using (ExecutionContext.SuppressFlow())
        {
            Task.Run(() => ConnectAndKeepConnectionAliveAsync(connectionCancellationToken), CancellationToken.None).FireAndForget();
            _publishTask = Task.Run(() => ProcessPublishQueueAsync(reader, connectionCancellationToken, publishCancellationToken), CancellationToken.None);
        }

        return default;
    }

    protected override async ValueTask DisconnectCoreAsync()
    {
        await _brokerClientCallbacksInvoker.InvokeAsync<IMqttClientDisconnectingCallback>(callback => callback
            .OnClientDisconnectingAsync(Configuration)).ConfigureAwait(false);

        // Stop accepting messages before connection cancellation can yield
        _publishQueueChannel.Writer.TryComplete();

        if (_connectCancellationTokenSource != null)
            await _connectCancellationTokenSource.CancelAsync().ConfigureAwait(false);

        // Allow pending publishes to finish before disconnecting the transport
        _publishCancellationTokenSource?.CancelAfter(Configuration.Timeout);
        await _publishTask.ConfigureAwait(false);

        _connectCancellationTokenSource?.Dispose();
        _connectCancellationTokenSource = null;

        _publishCancellationTokenSource?.Dispose();
        _publishCancellationTokenSource = null;

        // The connection loop was canceled above: its native connect, if any, ends promptly, and no other one starts afterward
        await _nativeConnectionSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            await UnsubscribeBeforeDisconnectingAsync().ConfigureAwait(false);

            if (_mqttClient.IsConnected)
            {
                await _mqttClient.DisconnectAsync().ConfigureAwait(false);
            }

            _mqttClientWasConnected = false;
        }
        finally
        {
            _nativeConnectionSemaphore.Release();
        }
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

    private async Task ConnectAndKeepConnectionAliveAsync(CancellationToken cancellationToken)
    {
        bool isFirstTry = true;

        // Owned by this loop, which ends when the client is disconnected: connecting it again starts a new loop
        ConnectionSetup setup = new();

        while (!cancellationToken.IsCancellationRequested)
        {
            if (!_mqttClient.IsConnected)
                isFirstTry = await TryConnectAsync(isFirstTry, setup, cancellationToken).ConfigureAwait(false);
            else if (setup.PendingStep != ConnectionSetup.Step.Completed && Status == ClientStatus.Initialized)
                await TrySetUpConnectionAsync(setup, cancellationToken).ConfigureAwait(false);

            await Task.Delay(ConnectionMonitorMillisecondsInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task<bool> TryConnectAsync(bool isFirstTry, ConnectionSetup setup, CancellationToken cancellationToken)
    {
        if (_mqttClientWasConnected)
        {
            _logger.LogConnectionLost(this);

            // The disconnect raises the Disconnected event itself
            if (cancellationToken.IsCancellationRequested)
                return false;

            _pendingReconnect = true;
            _isHandlingConnectionLoss = true;

            try
            {
                await Disconnected.InvokeAsync(this).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogConnectError(this, ex);
                return false;
            }
            finally
            {
                _isHandlingConnectionLoss = false;
            }

            if (cancellationToken.IsCancellationRequested)
                return false;

            _mqttClientWasConnected = false;
        }

        if (!await TryConnectClientAsync(isFirstTry, cancellationToken).ConfigureAwait(false) ||
            cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (_pendingReconnect)
        {
            _pendingReconnect = false;
            _logger.LogReconnected(this);
        }

        setup.Restart();
        await TrySetUpConnectionAsync(setup, cancellationToken).ConfigureAwait(false);

        return true;
    }

    // Runs the pending steps of the setup of the connection. A failed step is retried by the connection loop, while the steps that
    // succeeded don't run again, unless the connection is lost and then the whole setup runs again.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task TrySetUpConnectionAsync(ConnectionSetup setup, CancellationToken cancellationToken)
    {
        try
        {
            if (setup.PendingStep == ConnectionSetup.Step.RaiseConnected)
            {
                await Connected.InvokeAsync(this).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                setup.PendingStep = ConnectionSetup.Step.Subscribe;
            }

            if (setup.PendingStep == ConnectionSetup.Step.Subscribe)
            {
                await SubscribeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                setup.PendingStep = ConnectionSetup.Step.RaiseSubscribed;
            }

            // The consumers aren't reported as connected if the broker rejected all the topic filters
            if (SubscribedTopicsFilters.Count > 0 || _subscribedTopicsFilters.Length == 0)
                await Subscribed.InvokeAsync(this).ConfigureAwait(false);

            setup.PendingStep = ConnectionSetup.Step.Completed;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The client is being disconnected, nothing to report
            return;
        }
        catch (Exception ex)
        {
            // Like the connection, the setup is retried until it succeeds, logging only the first failure as a warning
            if (setup.IsFirstTry)
                _logger.LogConnectError(this, ex);
            else
                _logger.LogConnectRetryError(this, ex);

            setup.IsFirstTry = false;
            return;
        }

        await InvokeConnectedCallbacksAsync(cancellationToken).ConfigureAwait(false);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task InvokeConnectedCallbacksAsync(CancellationToken cancellationToken)
    {
        // The setup is complete: a failing callback is only logged and doesn't cause the setup to be retried
        try
        {
            await _brokerClientCallbacksInvoker.InvokeAsync<IMqttClientConnectedCallback>(callback => callback.OnClientConnectedAsync(Configuration)).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The client is being disconnected, nothing to report
        }
        catch (Exception ex)
        {
            _logger.LogConnectError(this, ex);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task<bool> TryConnectClientAsync(bool isFirstTry, CancellationToken cancellationToken)
    {
        try
        {
            await ConnectClientCoreAsync(cancellationToken).ConfigureAwait(false);

            // The client might briefly connect and then disconnect immediately (e.g., when connecting with
            // a clientId which is already in use) -> wait 5 seconds and test if we are connected for real
            // (Not very elegant, but we do this only for the real client, to avoid slowing down the tests)
            if (_mqttClient is MqttClient)
                await Task.Delay(ConnectionCheckDelayMilliseconds, cancellationToken).ConfigureAwait(false);

            if (!_mqttClient.IsConnected)
                throw new MqttConnectException("The call to ConnectAsync returned but the client is not connected.");

            return true;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The connection attempt was aborted because the client is being disconnected
            return false;
        }
        catch (Exception ex)
        {
            if (isFirstTry)
                _logger.LogConnectError(this, ex);
            else
                _logger.LogConnectRetryError(this, ex);

            return false;
        }
    }

    private async Task ConnectClientCoreAsync(CancellationToken cancellationToken)
    {
        await _nativeConnectionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // The disconnect cancels the token before waiting for the semaphore: checked while holding it, so that either no session
            // is established or the disconnect finds it and disconnects it
            cancellationToken.ThrowIfCancellationRequested();

            // MQTTnet applies the configured timeout only when the token cannot be canceled
            using CancellationTokenSource timeoutCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellationTokenSource.CancelAfter(Configuration.Timeout);

            await _mqttClient.ConnectAsync(Configuration.GetMqttClientOptions(), timeoutCancellationTokenSource.Token).ConfigureAwait(false);

            // A canceled attempt isn't reported as connected: the disconnect, waiting for the semaphore, disconnects its session
            cancellationToken.ThrowIfCancellationRequested();
            _mqttClientWasConnected = true;
        }
        finally
        {
            _nativeConnectionSemaphore.Release();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception forwarded")]
    private async Task ProcessPublishQueueAsync(
        ChannelReader<QueuedMessage> reader,
        CancellationToken connectionCancellationToken,
        CancellationToken publishCancellationToken)
    {
        // Drain even after the flush timeout so every accepted message gets a result
        await foreach (QueuedMessage queuedMessage in reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                publishCancellationToken.ThrowIfCancellationRequested();
                await PublishToTopicAsync(queuedMessage, connectionCancellationToken, publishCancellationToken).ConfigureAwait(false);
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
            callback.Invoke(argument);
        }
        catch (Exception ex)
        {
            _logger.LogProduceCallbackError(this, ex);
        }
    }

    private async Task PublishToTopicAsync(
        QueuedMessage queuedMessage,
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

            // A disconnected subscriber may be waiting for this publish before it can finish stopping
            if (_isHandlingConnectionLoss)
                throw new ProduceException("Cannot publish while the lost MQTT connection is being cleaned up.");

            await Task.Delay(1, publishCancellationToken).ConfigureAwait(false);
        }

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

    private Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs messageReceivedEventArgs) =>
        MessageReceived.InvokeAsync(messageReceivedEventArgs).AsTask();

    // The reason in the event args is the one MQTTnet holds, which may come from an earlier connection: only the exception is current.
    // A connection closed by a DISCONNECT packet, by the peer without one, or by Silverback has no exception, except when a pending
    // request (e.g. a keep-alive ping) failed because of the DISCONNECT packet, which was already logged.
    private Task OnNativeClientDisconnectedAsync(MqttClientDisconnectedEventArgs eventArgs)
    {
        if (eventArgs is { ClientWasConnected: true, Exception: not (null or MqttClientUnexpectedDisconnectReceivedException) })
            LogConnectionLostReason(null, null, eventArgs.Exception);

        return Task.CompletedTask;
    }

    // MQTTnet would skip the Disconnected handlers registered after this one, or break its receive loop, if a logging provider threw
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failing logger must not affect the MQTT client")]
    private void LogConnectionLostReason(MqttDisconnectReasonCode? reason, string? reasonString, Exception? exception)
    {
        try
        {
            _logger.LogConnectionLostReason(this, reason, reasonString, exception);
        }
        catch (Exception)
        {
            // Ignore
        }
    }

    private sealed class ConnectionSetup
    {
        public enum Step
        {
            Completed,

            RaiseConnected,

            Subscribe,

            RaiseSubscribed
        }

        // The next step to run, or Completed if the setup succeeded (or the client isn't connected yet)
        public Step PendingStep { get; set; }

        public bool IsFirstTry { get; set; }

        public void Restart()
        {
            PendingStep = Step.RaiseConnected;
            IsFirstTry = true;
        }
    }

    private sealed record QueuedMessage(
        byte[]? Content,
        IReadOnlyCollection<MessageHeader>? Headers,
        MqttProducerEndpoint Endpoint,
        Action<IBrokerMessageIdentifier?> OnSuccess,
        Action<Exception> OnError);
}
