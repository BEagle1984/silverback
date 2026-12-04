// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using MQTTnet;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Implementations;
using MQTTnet.Packets;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     Wraps the <see cref="MQTTnet.MqttClientFactory" />.
/// </summary>
public class MqttNetClientFactory : IMqttNetClientFactory, IDisconnectPacketReportingMqttNetClientFactory
{
    private readonly IMqttNetLogger _mqttNetLogger;

    private readonly MqttClientFactory _factory = new();

    /// <summary>
    ///     Initializes a new instance of the <see cref="MqttNetClientFactory" /> class.
    /// </summary>
    /// <param name="mqttNetLogger">
    ///     The <see cref="IMqttNetLogger" />.
    /// </param>
    public MqttNetClientFactory(IMqttNetLogger mqttNetLogger)
    {
        _mqttNetLogger = mqttNetLogger;
    }

    /// <inheritdoc cref="IMqttNetClientFactory.CreateClient" />
    public IMqttClient CreateClient() => _factory.CreateMqttClient(_mqttNetLogger);

    /// <inheritdoc cref="IDisconnectPacketReportingMqttNetClientFactory.CreateClient" />
    // A subclass can only customize the client by re-implementing IMqttNetClientFactory: none gets the packets reported, so that its
    // client is always used
    IMqttClient IDisconnectPacketReportingMqttNetClientFactory.CreateClient(Action<MqttDisconnectPacket> onDisconnectPacketReceived) =>
        GetType() == typeof(MqttNetClientFactory)
            ? _factory.CreateMqttClient(
                _mqttNetLogger,
                new DisconnectPacketReportingMqttClientAdapterFactory(new MqttClientAdapterFactory(), onDisconnectPacketReceived))
            : ((IMqttNetClientFactory)this).CreateClient();
}
