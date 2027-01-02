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
    /// <remarks>
    ///     The client is initialized only once the handlers return. They run on another thread, like the ones of the other events, without the
    ///     <see cref="System.Threading.AsyncLocal{T}" /> values of the code that called <see cref="ConnectAsync" />. They can call the methods
    ///     of the client, also through a task that they start: the call doesn't wait, and a failure is only logged. They must not wait for a
    ///     later event of the client in any other way, for example for a signal set by other code.
    /// </remarks>
    AsyncEvent<BrokerClient> Initializing { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the <see cref="ConnectAsync" /> method has been called
    ///     and the client has been successfully initialized. The connection with the broker will eventually be established.
    /// </summary>
    /// <remarks>
    ///     The client can be disconnected while the handlers are still running, hence they can wait for its later events, or for the methods of
    ///     the client that they call. They must not wait for the return of the <see cref="ConnectAsync" /> or <see cref="ReconnectAsync" /> call
    ///     that is waiting for them. If a handler fails, the client is disconnected: <see cref="ConnectAsync" /> throws, while a reconnection is
    ///     repeated.
    /// </remarks>
    AsyncEvent<BrokerClient> Initialized { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the <see cref="DisconnectAsync" /> method is called
    ///     and the client is disconnecting.
    /// </summary>
    /// <remarks>
    ///     This event is raised before a requested disconnect, including a reconnect initiated via <see cref="ReconnectAsync" />.
    ///     It is not raised when the underlying connection is unexpectedly lost. Consequently, <see cref="Disconnected" />
    ///     can be raised without a preceding <see cref="Disconnecting" /> event.
    ///     <para>
    ///         The client is disconnected only once the handlers return. All of them are invoked and the client is disconnected anyway, even if
    ///         one fails. What they can call and wait for is described for <see cref="Initializing" />.
    ///     </para>
    /// </remarks>
    AsyncEvent<BrokerClient> Disconnecting { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the client is disconnected.
    /// </summary>
    /// <remarks>
    ///     All the handlers are invoked, even if one fails. After a requested disconnect, the <see cref="Status" /> changes only once they
    ///     return. What they can call and wait for is described for <see cref="Initializing" />.
    ///     <para>
    ///         When an MQTT connection is lost, the client connects again without waiting for the handlers, which can therefore wait for the
    ///         methods of the client. A failure is only logged. If the connection is lost several times while the handlers are running, they are
    ///         invoked only once more.
    ///     </para>
    /// </remarks>
    AsyncEvent<BrokerClient> Disconnected { get; }

    /// <summary>
    ///     Gets a value indicating whether the client is connected to the broker.
    /// </summary>
    ClientStatus Status { get; }

    /// <summary>
    ///     Initializes the connection to the message broker.
    /// </summary>
    /// <remarks>
    ///     If the client is being disconnected, or is about to be because the processing of a message failed, the method waits for it to be
    ///     disconnected and connects it again. If the client is being connected by another call, the method waits for it and throws the same
    ///     exception if it fails. It does nothing while the clients are being disconnected because the application is stopping.
    ///     A consumer that was stopped (e.g. with <see cref="IConsumer.StopAsync(bool)" />, or by an error policy) is started as well, unless
    ///     the client is <see cref="ClientStatus.Initialized" /> already (with MQTT, also while a lost connection is being recovered).
    ///     <para>
    ///         The method returns without throwing if the client is disconnected in the meantime: check the <see cref="Status" />. When it isn't
    ///         awaited, the client can still be connecting: await it before calling <see cref="IConsumer.StartAsync" />.
    ///     </para>
    ///     <para>
    ///         When called by the code processing the messages of the client (e.g. a subscriber or an error policy callback), or by a handler of
    ///         an event other than <see cref="Initialized" />, the method doesn't wait and a failure is only logged. When called by the code
    ///         processing the messages of another client, or by its handlers, it doesn't wait either if this client is already being connected
    ///         or disconnected. The same applies to <see cref="DisconnectAsync" /> and <see cref="ReconnectAsync" />.
    ///     </para>
    ///     <para>
    ///         The code that a disconnection waits for, such as a subscriber or an event handler, must not wait for other code that calls this
    ///         method, <see cref="DisconnectAsync" /> or <see cref="ReconnectAsync" /> on the same client, since both would wait forever.
    ///     </para>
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
    ///         The client is always disconnected, also if a handler of the <see cref="Disconnecting" /> or <see cref="Disconnected" />
    ///         event, the MQTT callback that precedes the disconnection, or closing the connection fails. The exception is thrown
    ///         afterwards, or an <see cref="AggregateException" /> if there are several ones: call <see cref="ConnectAsync" /> to connect
    ///         the client again.
    ///     </para>
    ///     <para>
    ///         If the client is already being disconnected, the method waits for it and throws the same exception. If it's still being
    ///         initialized, the method waits for that too, and the client is disconnected right afterwards.
    ///     </para>
    ///     <para>
    ///         See <see cref="ConnectAsync" /> for the calls made by the handlers and for what the subscribers must not wait for.
    ///     </para>
    ///     <para>
    ///         The subscribers of two clients must not disconnect or reconnect each other's client and wait for it, since each
    ///         disconnection would wait for the other subscriber to complete.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="AggregateException">
    ///     Several handlers or callbacks failed, or one of them and closing the connection.
    /// </exception>
    ValueTask DisconnectAsync();

    /// <summary>
    ///     Disconnects and reconnects the client.
    /// </summary>
    /// <remarks>
    ///     This is used to recover when the consumer is stuck in state where it's not able to rollback or commit anymore.
    ///     A consumer that was stopped with <see cref="IConsumer.StopAsync(bool)" />, or by an error policy, isn't started again, unless no
    ///     connect was requested before.
    ///     The method does nothing once the client was disconnected (with <see cref="DisconnectAsync" />, or because the processing of a
    ///     message failed), or while it's about to be: call <see cref="ConnectAsync" /> instead.
    ///     If connecting fails, it's repeated after a delay until it succeeds, or until the client is disconnected. The method waits for it. It
    ///     doesn't throw if a handler or a callback fails while disconnecting: the failure is logged and the client connects again.
    ///     When called by the code processing the messages of the client (e.g. a subscriber or an error policy callback), the method
    ///     doesn't wait and a failure is only logged, as for <see cref="DisconnectAsync" />.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask ReconnectAsync();
}
