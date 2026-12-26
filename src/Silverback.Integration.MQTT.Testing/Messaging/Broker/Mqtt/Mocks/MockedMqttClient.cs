// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Diagnostics.PacketInspection;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt.Mocks;

/// <summary>
///     A mocked implementation of <see cref="IMqttClient" /> from MQTTnet that connects with an in-memory
///     broker.
/// </summary>
public sealed class MockedMqttClient : IMqttClient
{
    private readonly IInMemoryMqttBroker _broker;

    private readonly IMockedMqttOptions _mockOptions;

    // Synchronizes the connection attempts with the disconnection. The broker is called while holding it, and sets OpenSession and
    // _readTask holding its own lock: the two locks must never be taken in the opposite order.
    private readonly System.Threading.Lock _connectionLock = new();

    // Set while a connection attempt is in progress
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Disposed by ConnectAsync")]
    private CancellationTokenSource? _connectCancellationTokenSource;

    // Completes when the last opened connection is closed and its message handlers returned. It's set when the connection is opened, so
    // that it's known before another thread can close the connection (e.g. when the session is taken over).
    private Task _readTask = Task.CompletedTask;

    private bool _isDisposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="MockedMqttClient" /> class.
    /// </summary>
    /// <param name="broker">
    ///     The <see cref="IInMemoryMqttBroker" />.
    /// </param>
    /// <param name="mockOptions">
    ///     The <see cref="IMockedMqttOptions" />.
    /// </param>
    public MockedMqttClient(IInMemoryMqttBroker broker, IMockedMqttOptions mockOptions)
    {
        _broker = Check.NotNull(broker);
        _mockOptions = Check.NotNull(mockOptions);
    }

    /// <inheritdoc cref="IMqttClient.ApplicationMessageReceivedAsync" />
    public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync;

    /// <inheritdoc cref="IMqttClient.ConnectedAsync" />
    public event Func<MqttClientConnectedEventArgs, Task>? ConnectedAsync;

    /// <inheritdoc cref="IMqttClient.ConnectingAsync" />
    public event Func<MqttClientConnectingEventArgs, Task>? ConnectingAsync;

    /// <inheritdoc cref="IMqttClient.DisconnectedAsync" />
    public event Func<MqttClientDisconnectedEventArgs, Task>? DisconnectedAsync;

    /// <inheritdoc cref="IMqttClient.InspectPacketAsync" />
    public event Func<InspectMqttPacketEventArgs, Task>? InspectPacketAsync;

    /// <inheritdoc cref="IMqttClient.IsConnected" />
    public bool IsConnected => OpenSession != null;

    /// <inheritdoc cref="IMqttClient.Options" />
    public MqttClientOptions? Options { get; private set; }

    // The session the client is connected to, if any
    internal ClientSession? OpenSession { get; private set; }

    /// <inheritdoc cref="IMqttClient.ConnectAsync" />
    /// <remarks>
    ///     It waits for the handlers of <see cref="ApplicationMessageReceivedAsync" /> invoked through the previous connection to
    ///     return, so they must not wait for the client to be connected again. <see cref="ConnectingAsync" /> is raised afterward, unless
    ///     the attempt was canceled in the meantime.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The client is already connected, or a connection attempt is already in progress.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    ///     The client was disconnected or disposed while connecting.
    /// </exception>
    public async Task<MqttClientConnectResult> ConnectAsync(MqttClientOptions options, CancellationToken cancellationToken = default)
    {
        Check.NotNull(options);

        using CancellationTokenSource connectCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        lock (_connectionLock)
        {
            Check.ThrowObjectDisposedIf(_isDisposed, this);

            if (IsConnected)
                throw new InvalidOperationException("It is not allowed to connect with a server after the connection is established.");

            if (_connectCancellationTokenSource != null)
                throw new InvalidOperationException("ConnectAsync shouldn't be called concurrently.");

            _connectCancellationTokenSource = connectCancellationTokenSource;
            Options = options;
        }

        try
        {
            // Like MQTTnet, let the handlers of the previous connection return before beginning the new one. The disconnection waited for
            // them already, unless the connection was closed by the broker.
            await _readTask.WaitAsync(connectCancellationTokenSource.Token).ConfigureAwait(false);
            connectCancellationTokenSource.Token.ThrowIfCancellationRequested();

            await InvokeHandlersAsync(ConnectingAsync, new MqttClientConnectingEventArgs(options)).ConfigureAwait(false);

            // In real time, for the client to connect also in a test whose fake clock is frozen
            await Task.Delay(_mockOptions.ConnectionDelay, connectCancellationTokenSource.Token).ConfigureAwait(false);

            // The session is registered only once the connection succeeded, so that a canceled attempt leaves no trace. The client
            // is connected from the registration on, like a real one that reports it only after the CONNACK.
            lock (_connectionLock)
            {
                connectCancellationTokenSource.Token.ThrowIfCancellationRequested();

                _broker.Connect(this);
            }
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            // Report the token of the caller instead of the linked one
            throw new TaskCanceledException(exception.Message, exception, cancellationToken);
        }
        finally
        {
            lock (_connectionLock)
            {
                _connectCancellationTokenSource = null;
            }
        }

        return new MqttClientConnectResult();
    }

    /// <inheritdoc cref="IMqttClient.DisconnectAsync" />
    /// <remarks>
    ///     Like MQTTnet, it waits for the handlers of <see cref="ApplicationMessageReceivedAsync" /> to return, so they must not wait for
    ///     the client to be disconnected.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     <see cref="ConnectAsync" /> has never been called.
    /// </exception>
    public Task DisconnectAsync(MqttClientDisconnectOptions options, CancellationToken cancellationToken = default)
    {
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        Task readTask;

        lock (_connectionLock)
        {
            _broker.Disconnect(this);
            AbortConnectionAttempt();

            // Read before another connection can replace it
            readTask = _readTask;
        }

        return readTask.WaitAsync(cancellationToken);
    }

    /// <inheritdoc cref="IMqttClient.SendEnhancedAuthenticationExchangeDataAsync" />
    public Task SendEnhancedAuthenticationExchangeDataAsync(MqttEnhancedAuthenticationExchangeData data, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <inheritdoc cref="IMqttClient.SubscribeAsync" />
    public Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
    {
        Check.NotNull(options);
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        // Like the real client, reject the invalid topic filters before subscribing
        options.TopicFilters.ForEach(filter => MqttTopicValidator.ThrowIfInvalidSubscribe(filter.Topic));

        _broker.Subscribe(this, options.TopicFilters);

        return Task.FromResult(
            new MqttClientSubscribeResult(
                0,
                [.. options.TopicFilters.Select(filter => new MqttClientSubscribeResultItem(filter, GetGrantedResultCode(filter)))],
                "",
                []));
    }

    /// <inheritdoc cref="IMqttClient.UnsubscribeAsync" />
    public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default)
    {
        Check.NotNull(options);
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        _broker.Unsubscribe(this, options.TopicFilters);

        return Task.FromResult(new MqttClientUnsubscribeResult(0, [], "", []));
    }

    /// <inheritdoc cref="IMqttClient.PublishAsync" />
    /// <exception cref="InvalidOperationException">
    ///     The client isn't connected.
    /// </exception>
    public async Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
    {
        Check.NotNull(applicationMessage);
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        if (Options == null)
            throw new InvalidOperationException("The client is not connected.");

        await _broker.PublishAsync(this, applicationMessage, Options).ConfigureAwait(false);

        return new MqttClientPublishResult(0, MqttClientPublishReasonCode.Success, "", []);
    }

    /// <inheritdoc cref="IMqttClient.PingAsync" />
    public Task PingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc cref="IDisposable.Dispose" />
    public void Dispose()
    {
        lock (_connectionLock)
        {
            _isDisposed = true;
            AbortConnectionAttempt();
        }
    }

    // Called by the broker, after closing the connection, when another client instance connects with the same client id. Like MQTTnet,
    // report the connection as lost: MQTT 5 brokers send a DISCONNECT packet with the session taken over reason, while MQTT 3.1.1
    // brokers just close the connection.
    internal void OnSessionTakenOver()
    {
        MqttClientDisconnectReason reason = Options?.ProtocolVersion >= MqttProtocolVersion.V500
            ? MqttClientDisconnectReason.SessionTakenOver
            : MqttClientDisconnectReason.NormalDisconnection;

        MqttClientDisconnectedEventArgs eventArgs = new(true, null, reason, "", [], null);

        Task.Run(() => DisconnectedAsync?.Invoke(eventArgs) ?? Task.CompletedTask).FireAndForget();
    }

    // Called by the session, while the broker holds its lock
    internal void OnConnectionOpened(ClientSession session, Func<Task> readMessagesAsync)
    {
        // Set before invoking any message handler, so that they see the client connected
        OpenSession = session;
        _readTask = Task.Run(readMessagesAsync);
    }

    // Called by the session, while the broker holds its lock
    internal void OnConnectionClosed() => OpenSession = null;

    internal Task HandleMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs eventArgs) =>
        InvokeHandlersAsync(ApplicationMessageReceivedAsync, eventArgs);

    // Like MQTTnet, await each handler before invoking the next one (awaiting the multicast delegate would only await the last one)
    private static async Task InvokeHandlersAsync<TEventArgs>(Func<TEventArgs, Task>? handlers, TEventArgs eventArgs)
    {
        foreach (Func<TEventArgs, Task> handler in Delegate.EnumerateInvocationList(handlers))
        {
            await handler.Invoke(eventArgs).ConfigureAwait(false);
        }
    }

    // The mocked broker always grants the requested quality of service
    private static MqttClientSubscribeResultCode GetGrantedResultCode(MqttTopicFilter filter) =>
        filter.QualityOfServiceLevel switch
        {
            MqttQualityOfServiceLevel.AtLeastOnce => MqttClientSubscribeResultCode.GrantedQoS1,
            MqttQualityOfServiceLevel.ExactlyOnce => MqttClientSubscribeResultCode.GrantedQoS2,
            _ => MqttClientSubscribeResultCode.GrantedQoS0
        };

    // Must be called holding the lock. The waits are canceled asynchronously, since the code awaiting the attempt would otherwise run while
    // holding the lock.
    private void AbortConnectionAttempt() => _connectCancellationTokenSource?.CancelAsync().FireAndForget();
}
