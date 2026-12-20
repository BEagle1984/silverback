// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Packets;

namespace Silverback.Messaging.Broker.Mqtt.Mocks;

/// <summary>
///     A mocked MQTT broker where the messages are just exchanged in-memory. Note that it isn't obviously
///     possible to accurately replicate the message broker behavior and this implementation is just intended
///     for testing purposes.
/// </summary>
public interface IInMemoryMqttBroker
{
    /// <summary>
    ///     Gets the <see cref="IClientSession" /> of the specified client.
    /// </summary>
    /// <param name="clientId">
    ///     The client id.
    /// </param>
    /// <returns>
    ///     The <see cref="IClientSession" />.
    /// </returns>
    /// <exception cref="System.InvalidOperationException">
    ///     No session (or more than one) exists for the specified client.
    /// </exception>
    IClientSession GetClientSession(string clientId);

    /// <summary>
    ///     Gets the messages that have been published to the specified topic.
    /// </summary>
    /// <param name="topic">
    ///     The topic.
    /// </param>
    /// <param name="server">
    ///     The server name used to identify the target broker. This must be specified when testing with multiple brokers.
    /// </param>
    /// <returns>
    ///     The messages published to the topic.
    /// </returns>
    IReadOnlyList<MqttApplicationMessage> GetMessages(string topic, string? server = null);

    /// <summary>
    ///     Connects the specified client.
    /// </summary>
    /// <remarks>
    ///     Called by the <see cref="MockedMqttClient" /> and not meant to be called directly: use
    ///     <see cref="MockedMqttClient.ConnectAsync" /> to connect a client. The client holds a lock during the call, so an implementation
    ///     must not wait for another thread that connects, disconnects or disposes the same client.
    /// </remarks>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <exception cref="System.InvalidOperationException">
    ///     The options of the <paramref name="client" /> aren't set.
    /// </exception>
    void Connect(MockedMqttClient client);

    /// <summary>
    ///     Disconnects the specified client.
    /// </summary>
    /// <remarks>
    ///     Called by the <see cref="MockedMqttClient" />. It can also be called directly to simulate a lost connection: the client is then
    ///     no longer connected, without raising <see cref="MockedMqttClient.DisconnectedAsync" />. The client may hold a lock during the
    ///     call, so an implementation must not wait for another thread that connects, disconnects or disposes the same client.
    /// </remarks>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <exception cref="System.InvalidOperationException">
    ///     The options of the <paramref name="client" /> aren't set.
    /// </exception>
    void Disconnect(MockedMqttClient client);

    /// <summary>
    ///     Subscribes the specified client to the specified topics, with QoS 0 (at most once).
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <param name="topics">
    ///     The name of the topics or the topic filter strings.
    /// </param>
    void Subscribe(MockedMqttClient client, IReadOnlyCollection<string> topics);

    /// <summary>
    ///     Subscribes the specified client to the specified topic filters, with their quality of service.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <param name="topicFilters">
    ///     The topic filters, including the requested quality of service, which is always granted.
    /// </param>
    void Subscribe(MockedMqttClient client, IReadOnlyCollection<MqttTopicFilter> topicFilters);

    /// <summary>
    ///     Unsubscribes the specified client from the specified topics.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <param name="topics">
    ///     The name of the topics or the topic filter strings.
    /// </param>
    void Unsubscribe(MockedMqttClient client, IReadOnlyCollection<string> topics);

    /// <summary>
    ///     Publishes a message.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <param name="message">
    ///     The <see cref="MqttApplicationMessage" /> to be published.
    /// </param>
    /// <param name="clientOptions">
    ///     The <see cref="MqttClientOptions" /> of the producing <see cref="MqttClient" />.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="System.InvalidOperationException">
    ///     The <paramref name="client" /> isn't connected.
    /// </exception>
    ValueTask PublishAsync(MockedMqttClient client, MqttApplicationMessage message, MqttClientOptions clientOptions);

    /// <summary>
    ///     Returns a <see cref="Task" /> that completes when all messages routed to the consumers have been
    ///     processed and committed.
    /// </summary>
    /// <param name="topicNames">
    ///     The names of the topics or the topic filters (including wildcards and shared subscriptions) to wait for. If not specified, all
    ///     topics are considered.
    /// </param>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="System.OperationCanceledException">
    ///     The <paramref name="cancellationToken" /> was canceled while waiting for the messages to be processed. If the token is already
    ///     canceled when the method is called, the method returns without throwing.
    /// </exception>
    Task WaitUntilAllMessagesAreConsumedAsync(IReadOnlyCollection<string> topicNames, CancellationToken cancellationToken = default);
}
