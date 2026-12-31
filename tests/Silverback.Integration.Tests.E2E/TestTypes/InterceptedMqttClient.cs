// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Diagnostics.PacketInspection;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Silverback.Messaging.Broker.Mqtt.Mocks;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Forwards everything to the mocked client, letting the RecordingMqttNetClientFactory intercept the acknowledgments and the disconnections
internal sealed class InterceptedMqttClient : IMqttClient
{
    private readonly RecordingMqttNetClientFactory _factory;

    private Func<MqttApplicationMessageReceivedEventArgs, Task>? _messageReceived;

    private int _connectionNumber;

    public InterceptedMqttClient(MockedMqttClient mockedClient, RecordingMqttNetClientFactory factory)
    {
        MockedClient = mockedClient;
        _factory = factory;
        MockedClient.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;
    }

    public event Func<MqttApplicationMessageReceivedEventArgs, Task> ApplicationMessageReceivedAsync
    {
        add => _messageReceived += value;
        remove => _messageReceived -= value;
    }

    public event Func<MqttClientConnectedEventArgs, Task> ConnectedAsync
    {
        add => MockedClient.ConnectedAsync += value;
        remove => MockedClient.ConnectedAsync -= value;
    }

    public event Func<MqttClientConnectingEventArgs, Task> ConnectingAsync
    {
        add => MockedClient.ConnectingAsync += value;
        remove => MockedClient.ConnectingAsync -= value;
    }

    public event Func<MqttClientDisconnectedEventArgs, Task> DisconnectedAsync
    {
        add => MockedClient.DisconnectedAsync += value;
        remove => MockedClient.DisconnectedAsync -= value;
    }

    public event Func<InspectMqttPacketEventArgs, Task> InspectPacketAsync
    {
        add => MockedClient.InspectPacketAsync += value;
        remove => MockedClient.InspectPacketAsync -= value;
    }

    public MockedMqttClient MockedClient { get; }

    public bool IsConnected => MockedClient.IsConnected;

    public MqttClientOptions Options => MockedClient.Options!;

    public Task<MqttClientConnectResult> ConnectAsync(MqttClientOptions options, CancellationToken cancellationToken = default)
    {
        if (_factory.IsBrokerUnavailable)
        {
            _factory.OnConnectionRefused(options.ClientId);
            throw new SocketException((int)SocketError.ConnectionRefused);
        }

        Interlocked.Increment(ref _connectionNumber);

        return MockedClient.ConnectAsync(options, cancellationToken);
    }

    public async Task DisconnectAsync(MqttClientDisconnectOptions options, CancellationToken cancellationToken = default)
    {
        await _factory.OnDisconnectingAsync(Options.ClientId);
        await MockedClient.DisconnectAsync(options, cancellationToken);
    }

    public Task PingAsync(CancellationToken cancellationToken = default) => MockedClient.PingAsync(cancellationToken);

    public Task<MqttClientPublishResult> PublishAsync(
        MqttApplicationMessage applicationMessage,
        CancellationToken cancellationToken = default) =>
        MockedClient.PublishAsync(applicationMessage, cancellationToken);

    public Task SendEnhancedAuthenticationExchangeDataAsync(
        MqttEnhancedAuthenticationExchangeData data,
        CancellationToken cancellationToken = default) =>
        MockedClient.SendEnhancedAuthenticationExchangeDataAsync(data, cancellationToken);

    public Task<MqttClientSubscribeResult> SubscribeAsync(
        MqttClientSubscribeOptions options,
        CancellationToken cancellationToken = default) =>
        MockedClient.SubscribeAsync(options, cancellationToken);

    public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(
        MqttClientUnsubscribeOptions options,
        CancellationToken cancellationToken = default) =>
        MockedClient.UnsubscribeAsync(options, cancellationToken);

    public void Dispose() => MockedClient.Dispose();

    // Delivers a message that the mocked broker doesn't know, e.g. to simulate the behavior of another broker
    public Task DeliverAsync(string topic, string payload, ushort packetIdentifier, bool isDuplicate)
    {
        MqttApplicationMessage message = new()
        {
            Topic = topic,
            Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload)),
            QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
            Dup = isDuplicate
        };

        return HandleMessageAsync(message, packetIdentifier, _ => Task.CompletedTask);
    }

    private async Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs eventArgs)
    {
        MqttApplicationMessageReceivedEventArgs interceptedEventArgs = await HandleMessageAsync(
            eventArgs.ApplicationMessage,
            eventArgs.PacketIdentifier,
            eventArgs.AcknowledgeAsync);

        eventArgs.AutoAcknowledge = interceptedEventArgs.AutoAcknowledge;
        eventArgs.ProcessingFailed = interceptedEventArgs.ProcessingFailed;
    }

    private async Task<MqttApplicationMessageReceivedEventArgs> HandleMessageAsync(
        MqttApplicationMessage message,
        ushort packetIdentifier,
        Func<CancellationToken, Task> acknowledgeAsync)
    {
        int connectionNumber = _connectionNumber;
        MqttApplicationMessageReceivedEventArgs eventArgs = new(
            Options.ClientId,
            message,
            new MqttPublishPacket
            {
                Topic = message.Topic,
                PacketIdentifier = packetIdentifier,
                QualityOfServiceLevel = message.QualityOfServiceLevel
            },
            async (_, cancellationToken) =>
            {
                // Like MQTTnet, while the mocked client ignores it
                if (!IsConnected)
                    throw new MqttClientNotConnectedException();

                await _factory.OnAcknowledgingAsync(message, () => connectionNumber == _connectionNumber, cancellationToken);
                await acknowledgeAsync.Invoke(cancellationToken);
            });

        if (_messageReceived != null)
            await _messageReceived.Invoke(eventArgs);

        return eventArgs;
    }
}
