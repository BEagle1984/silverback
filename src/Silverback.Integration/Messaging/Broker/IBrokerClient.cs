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
    /// <remarks>
    ///     The client isn't connected while it's still being disconnected: call <see cref="ReconnectAsync" /> instead of
    ///     <see cref="DisconnectAsync" /> followed by <see cref="ConnectAsync" />, or <see cref="ConnectAsync" /> again once it's disconnected.
    ///     A consumer that was stopped (e.g. with <see cref="IConsumer.StopAsync(bool)" />, or by an error policy) is started as well, unless
    ///     the client is <see cref="ClientStatus.Initialized" /> already (with MQTT, also while a lost connection is being recovered) and wasn't
    ///     just left so by a failed connect, which is then repeated.
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    ValueTask ConnectAsync();

    /// <summary>
    ///     Disconnects from the message broker.
    /// </summary>
    /// <remarks>
    ///     When called by the code processing the messages of the client (e.g. a subscriber or an error policy callback), the method
    ///     doesn't wait, since the disconnection waits for that very processing to complete. No further message is taken up, but the
    ///     client is disconnected only later, and a failure is only logged. See <see cref="IConsumer.StopAsync(bool)" /> for the details.
    ///     <para>
    ///         If a handler of the <see cref="Disconnecting" /> event fails, the exception is thrown and the client stays connected, but its
    ///         consumer is stopped: call <see cref="IConsumer.StartAsync" /> to consume again. The same applies to the MQTT callback that
    ///         precedes the disconnection. An MQTT client that isn't connected to the broker (e.g. because the connection was lost) is
    ///         disconnected anyway before throwing.
    ///     </para>
    ///     <para>
    ///         With MQTT, if closing the connection fails, for example because it breaks at that moment, or if a handler of the
    ///         <see cref="Disconnected" /> event fails, the exception is thrown but the client is disconnected: call
    ///         <see cref="ConnectAsync" /> to connect it again.
    ///     </para>
    ///     <para>
    ///         The subscribers of two clients must not disconnect or reconnect each other's client and wait for it, since each
    ///         disconnection would wait for the other subscriber to complete.
    ///     </para>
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
    ///     A consumer that was stopped with <see cref="IConsumer.StopAsync(bool)" />, or by an error policy, isn't started again, unless no
    ///     connect was requested before.
    ///     The method does nothing while the client is being connected or disconnected, once it was disconnected (with
    ///     <see cref="DisconnectAsync" />, or because the processing of a message failed), or while it's about to be: call
    ///     <see cref="ConnectAsync" /> once it's disconnected.
    ///     It doesn't throw if a handler of the <see cref="Disconnecting" /> event, or the MQTT callback that precedes the disconnection,
    ///     fails: the disconnection is repeated after a delay, until it succeeds. An MQTT client that isn't connected to the broker is
    ///     reconnected right away instead.
    ///     When called by the code processing the messages of the client (e.g. a subscriber or an error policy callback), the method
    ///     doesn't wait and a failure is only logged, as for <see cref="DisconnectAsync" />.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask ReconnectAsync();
}
