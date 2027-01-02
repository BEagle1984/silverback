// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Configuration;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnBrokerClientsConnectedAsync" /> callback.
/// </summary>
public interface IBrokerClientsConnectedCallback : IBrokerClientsCallback
{
    /// <summary>
    ///     Called when all clients have been configured and connected.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When the connection is retried (see <see cref="BrokerClientConnectionOptions.RetryOnFailure" />), a client that was
    ///         disconnected in the meantime (e.g. with <see cref="IBrokerClient.DisconnectAsync" /> or because of a failed message) isn't
    ///         connected again.
    ///     </para>
    ///     <para>
    ///         <see cref="IBrokerClientsConnector.DisconnectAsync" /> and the application shutdown wait for the callback that is running
    ///         before disconnecting the clients, since it can be producing, and skip the ones that haven't begun yet. They are all called
    ///         again once <see cref="IBrokerClientsConnector.ConnectAsync" /> connects the clients again.
    ///     </para>
    ///     <para>
    ///         Pass the <see cref="BrokerClientsConnectedCallbackContext.CancellationToken" />, which is canceled when the application is
    ///         stopping, to every call that can take long. Otherwise a callback that publishes to an MQTT broker that can't be reached, for
    ///         example, keeps the application from stopping. A callback canceled that way is logged, but not as an error.
    ///     </para>
    ///     <para>
    ///         The callback must not wait for the clients to be disconnected, nor without a limit for messages to be processed (e.g. until a
    ///         consumer is caught up), since the consumer can be stopped in the meantime, also without stopping the application.
    ///     </para>
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback, containing the connected clients and the <see cref="System.Threading.CancellationToken" />.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context);
}
