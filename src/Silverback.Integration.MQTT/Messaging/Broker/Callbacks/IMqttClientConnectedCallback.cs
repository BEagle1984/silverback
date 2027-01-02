// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using MQTTnet;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnClientConnectedAsync" /> callback.
/// </summary>
public interface IMqttClientConnectedCallback : IMqttClientCallback
{
    /// <summary>
    ///     Called when the underlying <see cref="IMqttClient" /> connects to the broker.
    /// </summary>
    /// <remarks>
    ///     The client doesn't wait for the returned <see cref="Task" />. If the connection is lost in the meantime, the client connects again
    ///     and the callback is called again only once it returned. It's called after the handlers of the
    ///     <see cref="IBrokerClient.Disconnected" /> event for the previous connections, unless the connection is lost again or the client is
    ///     disconnected in the meantime.
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context);
}
