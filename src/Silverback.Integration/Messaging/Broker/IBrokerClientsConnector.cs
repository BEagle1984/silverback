// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Initializes and connects the configured producers and consumers.
/// </summary>
public interface IBrokerClientsConnector
{
    /// <summary>
    ///     Calls all the IBrokerClientsInitializer and initializes the producers and consumers.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask InitializeAsync();

    /// <summary>
    ///     Calls all the IBrokerClientsInitializer and initializes the producers and consumers (if <see cref="InitializeAsync" /> wasn't
    ///     called yet), then initializes the connection to the message broker(s).
    /// </summary>
    /// <remarks>
    ///     The method waits for the handlers of the <see cref="IBrokerClient.Initialized" /> event of all the clients, also of the ones that are
    ///     connected already, and for the <see cref="Callbacks.IBrokerClientsConnectedCallback" />. It returns earlier, without throwing, if
    ///     the clients are disconnected in the meantime or the application is stopping. It does nothing while the clients are being
    ///     disconnected because the application is stopping. When called by a subscriber, or by a handler of an event of a client, it waits
    ///     only for the clients that it begins to connect.
    /// </remarks>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> used to cancel the operation. Once the clients are being connected, it only keeps the failed
    ///     connects from being repeated.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Stops all the consumers to prevent them from consuming any more messages, and waits for the ones being processed. The messages
    ///     still being processed by a consumer that is already stopped (e.g. because the connection was lost) aren't waited for.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask StopConsumersAsync();

    /// <summary>
    ///     Disconnects all the producers and consumers.
    /// </summary>
    /// <remarks>
    ///     The method waits for the <see cref="Callbacks.IBrokerClientsConnectedCallback" /> that is already running before disconnecting the
    ///     clients, but not for the clients to be connected. When called by a subscriber, or by a handler of an event of a client, it doesn't
    ///     wait for the callback, nor for the clients that are already being connected or disconnected.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask DisconnectAsync();
}
