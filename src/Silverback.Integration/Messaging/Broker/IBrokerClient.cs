// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Wraps the underlying client libraries (e.g. Kafka consumers and producers or Mqtt clients) and handles the connection
///     lifecycle.
/// </summary>
public interface IBrokerClient : IDisposable, IAsyncDisposable
{
    /// <summary>
    ///     Gets the client name.
    /// </summary>
    string Name { get; }

    /// <summary>
    ///     Gets the name to be displayed in the human-targeted output (e.g. logs, health checks result, etc.).
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the <see cref="ConnectAsync" /> method is called
    ///     and the client is initializing.
    /// </summary>
    AsyncEvent<BrokerClient> Initializing { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the <see cref="ConnectAsync" /> method has been called
    ///     and the client has been successfully initialized. The connection with the broker will eventually be established.
    /// </summary>
    AsyncEvent<BrokerClient> Initialized { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the <see cref="DisconnectAsync" /> method is called
    ///     and the client is disconnecting.
    /// </summary>
    /// <remarks>
    ///     This event is raised before a requested disconnect, including a reconnect initiated via <see cref="ReconnectAsync" />.
    ///     It is not raised when the underlying connection is unexpectedly lost. Consequently, <see cref="Disconnected" />
    ///     can be raised without a preceding <see cref="Disconnecting" /> event.
    /// </remarks>
    AsyncEvent<BrokerClient> Disconnecting { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the client is disconnected.
    /// </summary>
    AsyncEvent<BrokerClient> Disconnected { get; }

    /// <summary>
    ///     Gets a value indicating whether the client is connected to the broker.
    /// </summary>
    ClientStatus Status { get; }

    /// <summary>
    ///     Initializes the connection to the message broker.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    ValueTask ConnectAsync();

    /// <summary>
    ///     Disconnects from the message broker.
    /// </summary>
    /// <remarks>
    ///     The code processing the messages (e.g. a subscriber) must not wait for it: the client waits for the processing to complete before
    ///     disconnecting.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask DisconnectAsync();

    /// <summary>
    ///     Disconnects and reconnects the client.
    /// </summary>
    /// <remarks>
    ///     This is used to recover when the consumer is stuck in state where it's not able to rollback or commit anymore.
    ///     The code processing the messages (e.g. a subscriber) must not wait for it: the client waits for the processing to complete before
    ///     disconnecting.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask ReconnectAsync();
}
