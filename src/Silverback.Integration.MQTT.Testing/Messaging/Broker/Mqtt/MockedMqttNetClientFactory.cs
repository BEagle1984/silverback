// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using MQTTnet;
using MQTTnet.Packets;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     The factory used to create the <see cref="MockedMqttClient" /> instances.
/// </summary>
public class MockedMqttNetClientFactory : IMqttNetClientFactory, IDisconnectPacketReportingMqttNetClientFactory
{
    private readonly IMockedMqttOptions _options;

    private readonly IInMemoryMqttBroker _broker;

    /// <summary>
    ///     Initializes a new instance of the <see cref="MockedMqttNetClientFactory" /> class.
    /// </summary>
    /// <param name="broker">
    ///     The <see cref="IInMemoryMqttBroker" />.
    /// </param>
    /// <param name="options">
    ///     The <see cref="IMockedMqttOptions" />.
    /// </param>
    public MockedMqttNetClientFactory(IInMemoryMqttBroker broker, IMockedMqttOptions options)
    {
        _broker = Check.NotNull(broker);
        _options = Check.NotNull(options);
    }

    /// <inheritdoc cref="IMqttNetClientFactory.CreateClient" />
    public IMqttClient CreateClient() => new MockedMqttClient(_broker, _options);

    /// <inheritdoc cref="IDisconnectPacketReportingMqttNetClientFactory.CreateClient" />
    // A subclass can only customize the client by re-implementing IMqttNetClientFactory: none gets the packets reported, so that its
    // client is always used
    IMqttClient IDisconnectPacketReportingMqttNetClientFactory.CreateClient(Action<MqttDisconnectPacket> onDisconnectPacketReceived) =>
        GetType() == typeof(MockedMqttNetClientFactory)
            ? new MockedMqttClient(_broker, _options, onDisconnectPacketReceived)
            : ((IMqttNetClientFactory)this).CreateClient();
}
