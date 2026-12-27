// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker;

/// <summary>
///     The state that a consumer shares with its client, which decides whether a connection can start the consumer and whether the client can
///     be connected again. Guarded by the <see cref="BrokerClient.ConnectionLock" />.
/// </summary>
internal sealed class ConsumerLifecycleState
{
    /// <summary>
    ///     The requests to disconnect the client that are carried out later, once the processing is completed.
    /// </summary>
    public enum Request
    {
        /// <summary>
        ///     No request is pending.
        /// </summary>
        None,

        /// <summary>
        ///     The consumer is being stopped (e.g. by an error policy) and the client is about to be disconnected.
        /// </summary>
        Stop,

        /// <summary>
        ///     The client is about to be disconnected and connected again.
        /// </summary>
        Reconnect
    }

    /// <summary>
    ///     Gets or sets the request that was accepted and whose processing is being completed, before the client is disconnected. The consumer
    ///     isn't started meanwhile. A disconnect by anyone else replaces it, while a stop by the user drops only a reconnection.
    /// </summary>
    public Request PendingRequest { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the consumer was stopped by the user or by an error policy: the connections don't start it,
    ///     until the user calls <see cref="IConsumer.StartAsync" />, or <see cref="IBrokerClient.ConnectAsync" /> while the client isn't
    ///     initialized, or was left so by a failed connect. The first connect ever requested by the user starts it in any case.
    /// </summary>
    public bool IsKeptStopped { get; set; }
}
