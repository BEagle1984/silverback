// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using MQTTnet;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     The factory used to create the <see cref="IMqttClient" /> instances.
/// </summary>
/// <remarks>
///     The created clients must raise <see cref="IMqttClient.ConnectingAsync" /> at every connection attempt, once the handlers of the
///     messages received by the previous connection returned. They must also return the result of the connection and not reconnect by
///     themselves. The clients created by MQTTnet do all this.
/// </remarks>
public interface IMqttNetClientFactory
{
    /// <summary>
    ///     Creates a new <see cref="IMqttClient" />.
    /// </summary>
    /// <returns>
    ///     The <see cref="IMqttClient" />.
    /// </returns>
    IMqttClient CreateClient();
}
