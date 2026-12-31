// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Exposes the mocked clients and their acknowledgments, e.g. to simulate a lost connection or a failed acknowledgment
public sealed class RecordingMqttNetClientFactory : IMqttNetClientFactory
{
    private readonly IServiceProvider _serviceProvider;

    private readonly ConcurrentQueue<InterceptedMqttClient> _clients = new();

    private readonly ConcurrentQueue<(string Payload, bool IsCurrentConnection)> _acknowledgments = new();

    private readonly ConcurrentQueue<string> _refusedClientIds = new();

    public RecordingMqttNetClientFactory(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    // The payloads of the messages whose acknowledgment was sent, in order
    public IReadOnlyList<string> Acknowledgments => [.. _acknowledgments.Select(acknowledgment => acknowledgment.Payload)];

    // The payloads of the messages whose acknowledgment was sent after connecting again
    public IReadOnlyList<string> LateAcknowledgments =>
    [
        .. _acknowledgments
            .Where(acknowledgment => !acknowledgment.IsCurrentConnection)
            .Select(acknowledgment => acknowledgment.Payload)
    ];

    // Awaited before the acknowledgment of the message with the specified payload is sent, which fails if it throws
    public Func<string, CancellationToken, Task>? Acknowledging { get; set; }

    // Awaited before the native client with the specified id is disconnected by its owner, which fails if it throws
    public Func<string, Task>? Disconnecting { get; set; }

    // Prevents the clients from connecting, but doesn't close the current connections
    public bool IsBrokerUnavailable { get; set; }

    public IMqttClient CreateClient()
    {
        InterceptedMqttClient client = new(
            new MockedMqttClient(
                _serviceProvider.GetRequiredService<IInMemoryMqttBroker>(),
                _serviceProvider.GetRequiredService<IMockedMqttOptions>()),
            this);
        _clients.Enqueue(client);

        return client;
    }

    // Closes the connection from the side of the broker, if the client is connected
    public void LoseConnection(string clientId)
    {
        foreach (InterceptedMqttClient client in _clients)
        {
            if (client.IsConnected && client.Options.ClientId == clientId)
                _serviceProvider.GetRequiredService<IInMemoryMqttBroker>().Disconnect(client.MockedClient);
        }
    }

    // Closes the connection of the client and prevents the clients from connecting again. Once a new connection is refused, the client has
    // handled the loss of the previous one, during which publishing fails.
    public Task MakeBrokerUnavailableAsync(string clientId)
    {
        IsBrokerUnavailable = true;
        LoseConnection(clientId);

        return AsyncTestingUtil.WaitAsync(() => _refusedClientIds.Contains(clientId));
    }

    // Delivers a message that the mocked broker doesn't know, e.g. to simulate the behavior of another broker
    public Task DeliverAsync(string clientId, string topic, string payload, ushort packetIdentifier, bool isDuplicate = false) =>
        _clients
            .Single(client => client.IsConnected && client.Options.ClientId == clientId)
            .DeliverAsync(topic, payload, packetIdentifier, isDuplicate);

    internal void OnConnectionRefused(string clientId) => _refusedClientIds.Enqueue(clientId);

    internal Task OnDisconnectingAsync(string clientId) => Disconnecting?.Invoke(clientId) ?? Task.CompletedTask;

    internal async Task OnAcknowledgingAsync(
        MqttApplicationMessage message,
        Func<bool> isCurrentConnection,
        CancellationToken cancellationToken)
    {
        string payload = Encoding.UTF8.GetString(message.Payload);

        if (Acknowledging != null)
            await Acknowledging.Invoke(payload, cancellationToken);

        _acknowledgments.Enqueue((payload, isCurrentConnection.Invoke()));
    }
}
