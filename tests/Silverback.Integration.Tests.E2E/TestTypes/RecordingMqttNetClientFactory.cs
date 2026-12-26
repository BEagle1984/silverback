// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Exposes the mocked clients, e.g. to simulate a lost connection
public sealed class RecordingMqttNetClientFactory : IMqttNetClientFactory
{
    private readonly IServiceProvider _serviceProvider;

    private readonly ConcurrentQueue<MockedMqttClient> _clients = new();

    public RecordingMqttNetClientFactory(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public IMqttClient CreateClient()
    {
        MockedMqttClient client = new(
            _serviceProvider.GetRequiredService<IInMemoryMqttBroker>(),
            _serviceProvider.GetRequiredService<IMockedMqttOptions>());
        _clients.Enqueue(client);

        return client;
    }

    // Closes the connection from the side of the broker, if the client is connected
    public void LoseConnection(string clientId)
    {
        foreach (MockedMqttClient client in _clients)
        {
            if (client.IsConnected && client.Options?.ClientId == clientId)
                _serviceProvider.GetRequiredService<IInMemoryMqttBroker>().Disconnect(client);
        }
    }
}
