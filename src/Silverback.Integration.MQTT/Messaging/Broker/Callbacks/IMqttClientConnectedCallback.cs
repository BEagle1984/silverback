// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using MQTTnet;
using Silverback.Messaging.Configuration.Mqtt;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnClientConnectedAsync" /> event handler.
/// </summary>
public interface IMqttClientConnectedCallback : IBrokerClientCallback
{
    /// <summary>
    ///     Called when the underlying <see cref="IMqttClient" /> connects to the broker.
    /// </summary>
    /// <remarks>
    ///     The client doesn't wait for the returned <see cref="Task" />. If the connection is lost in the meantime, the client connects again
    ///     and the callback is called again only once it returned. It isn't called if the client is disconnected in the meantime.
    /// </remarks>
    /// <param name="configuration">
    ///     The client configuration.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnClientConnectedAsync(MqttClientConfiguration configuration);
}
