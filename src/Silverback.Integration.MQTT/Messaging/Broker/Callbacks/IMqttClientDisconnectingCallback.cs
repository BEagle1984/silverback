// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using MQTTnet;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnClientDisconnectingAsync" /> callback.
/// </summary>
public interface IMqttClientDisconnectingCallback : IMqttClientCallback
{
    /// <summary>
    ///     Called when the underlying <see cref="IMqttClient" /> is disconnecting from the broker.
    /// </summary>
    /// <remarks>
    ///     The client is disconnected once the callback returns, even if it fails: the exception is logged, the other callbacks are called, and
    ///     <see cref="IBrokerClient.DisconnectAsync" /> throws it once the client is disconnected.
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnClientDisconnectingAsync(MqttClientDisconnectingCallbackContext context);
}
