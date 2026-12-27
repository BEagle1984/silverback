// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Configuration;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnBrokerClientsConnectedAsync" /> callback.
/// </summary>
public interface IBrokerClientsConnectedCallback : IBrokerClientCallback
{
    /// <summary>
    ///     Called when all clients have been configured and connected.
    /// </summary>
    /// <remarks>
    ///     When the connection is retried (see <see cref="BrokerClientConnectionOptions.RetryOnFailure" />), a client that was disconnected in
    ///     the meantime, with its consumer stopped (e.g. because of a failed message), isn't connected again.
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnBrokerClientsConnectedAsync();
}
