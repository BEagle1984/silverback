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
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnClientDisconnectingAsync(MqttClientDisconnectingCallbackContext context);
}
