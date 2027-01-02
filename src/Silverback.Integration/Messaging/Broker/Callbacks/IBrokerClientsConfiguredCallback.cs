// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnBrokerClientsConfiguredAsync" /> callback.
/// </summary>
public interface IBrokerClientsConfiguredCallback : IBrokerClientsCallback
{
    /// <summary>
    ///     Called when all clients have been configured.
    /// </summary>
    /// <param name="context">
    ///     The context of the callback, containing the configured clients.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnBrokerClientsConfiguredAsync(BrokerClientsConfiguredCallbackContext context);
}
