// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using MQTTnet;
using MQTTnet.Packets;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     Creates <see cref="IMqttClient" /> instances that report the DISCONNECT packets received from the broker.
/// </summary>
/// <remarks>
///     MQTTnet doesn't expose the received DISCONNECT packets: its <c>DisconnectedAsync</c> event carries the last reason it received,
///     which can't be told apart from the reason of an earlier connection.
/// </remarks>
internal interface IDisconnectPacketReportingMqttNetClientFactory
{
    /// <summary>
    ///     Creates a new <see cref="IMqttClient" />.
    /// </summary>
    /// <param name="onDisconnectPacketReceived">
    ///     The callback invoked with each DISCONNECT packet received from the broker, before the client disconnects.
    /// </param>
    /// <returns>
    ///     The <see cref="IMqttClient" />.
    /// </returns>
    IMqttClient CreateClient(Action<MqttDisconnectPacket> onDisconnectPacketReceived);
}
