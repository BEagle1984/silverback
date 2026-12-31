// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Packets;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     Wraps the underlying <see cref="MqttClient" /> and handles the connection lifecycle.
/// </summary>
public interface IMqttClientWrapper : IBrokerClient
{
    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the connection with the broker is established.
    /// </summary>
    AsyncEvent<BrokerClient> Connected { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the topics are successfully subscribed. It isn't fired if the
    ///     broker rejects all the topic filters.
    /// </summary>
    AsyncEvent<BrokerClient> Subscribed { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the client is about to close the connection with the broker, after the
    ///     <see cref="IBrokerClient.Disconnecting" /> event and the <see cref="IMqttClientDisconnectingCallback" />, also if the connection
    ///     was lost or not established yet. No connection is established until the next connect, and the current one is closed only once the
    ///     handlers complete, also if one fails: they must not wait for the client to be disconnected or reconnected. The loss of the
    ///     connection doesn't fire it by itself (see <see cref="ConnectionLost" />).
    /// </summary>
    AsyncEvent<BrokerClient> ConnectionClosing { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired by each attempt to connect to the broker, before any message can be received.
    ///     No message received by the previous connections can follow. The argument is the number of the attempt, which identifies the
    ///     connection and is unrelated to the MQTT session kept by the broker. The connection is established only once the handlers complete:
    ///     they must not wait for the client to be disconnected or reconnected, nor for a message to be produced with it.
    /// </summary>
    AsyncEvent<int> SessionOpening { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when the client notices that the connection was lost, before connecting
    ///     again. The argument is the number of the lost connection (see
    ///     <see cref="SessionOpening" />), which might not be the last one anymore.
    /// </summary>
    AsyncEvent<int> ConnectionLost { get; }

    /// <summary>
    ///     Gets the <see cref="AsyncEvent{TArg}" /> that is fired when a message is received.
    /// </summary>
    AsyncEvent<MqttApplicationMessageReceivedEventArgs> MessageReceived { get; }

    /// <summary>
    ///     Gets a value indicating whether the client is connected with the broker.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    ///     Gets the client configuration.
    /// </summary>
    MqttClientConfiguration Configuration { get; }

    /// <summary>
    ///     Gets the subscribed topics filters, excluding the ones rejected by the broker at the last subscription.
    /// </summary>
    IReadOnlyCollection<MqttTopicFilter> SubscribedTopicsFilters { get; }

    /// <summary>
    ///     Produces the message to the specified endpoint.
    /// </summary>
    /// <param name="content">
    ///     The message content.
    /// </param>
    /// <param name="headers">
    ///     The message headers.
    /// </param>
    /// <param name="endpoint">
    ///     The destination endpoint (topic).
    /// </param>
    /// <param name="onSuccess">
    ///     A callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     A callback to be invoked when an error occurs trying to produce the message.
    /// </param>
    void Produce(
        byte[]? content,
        IReadOnlyCollection<MessageHeader>? headers,
        MqttProducerEndpoint endpoint,
        Action<IBrokerMessageIdentifier?> onSuccess,
        Action<Exception> onError);

    /// <summary>
    ///     Subscribes to all configured topics and starts consuming messages.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task SubscribeAsync();

    /// <summary>
    ///     Unsubscribes from the subscribed topics, excluding the topic filters rejected by the broker at the last subscription.
    /// </summary>
    /// <remarks>
    ///     The broker acknowledgment is awaited for up to the configured <see cref="MqttClientConfiguration.Timeout" />. The topic filters
    ///     whose unsubscription is rejected by the broker are logged, without failing.
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task UnsubscribeAsync();

    /// <summary>
    ///     Closes a connection that can't be used anymore, without waiting. The messages produced from now on aren't sent through it. It's
    ///     then handled as a lost connection: the <see cref="ConnectionLost" /> event is fired and the client connects again, unless it's
    ///     being disconnected.
    /// </summary>
    /// <param name="sessionNumber">
    ///     The number of the connection (see <see cref="SessionOpening" />). Nothing happens if it isn't the last one anymore.
    /// </param>
    void CloseBrokenConnection(int sessionNumber);
}
