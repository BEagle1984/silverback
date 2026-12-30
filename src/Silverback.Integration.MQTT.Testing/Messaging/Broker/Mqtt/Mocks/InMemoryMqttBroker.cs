// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt.Mocks;

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Used via DI")]
internal sealed class InMemoryMqttBroker : IInMemoryMqttBroker, IDisposable
{
    private readonly Dictionary<string, ClientSession> _sessions = [];

    private readonly System.Threading.Lock _sessionsLock = new();

    private readonly Dictionary<string, List<MqttApplicationMessage>> _messagesByTopic = [];

    private readonly System.Threading.Lock _messagesByTopicLock = new();

    // The index of the next session receiving the messages of each shared subscription, per broker (synchronized with the sessions)
    private readonly Dictionary<(string? Broker, string Group, string Topic), int> _sharedSubscriptionIndexes = [];

    private readonly Func<CancellationToken, Task> _waitPollingDelay;

    private readonly ConcurrentQueue<string> _outOfOrderAcknowledgments = new();

    public InMemoryMqttBroker()
        : this(cancellationToken => Task.Delay(10, cancellationToken))
    {
    }

    // Lets the tests control the delay between the checks of WaitUntilAllMessagesAreConsumedAsync
    internal InMemoryMqttBroker(Func<CancellationToken, Task> waitPollingDelay)
    {
        _waitPollingDelay = waitPollingDelay;
    }

    /// <summary>
    ///     Gets the description of each QoS 1 or 2 acknowledgment that was received while a message delivered earlier through the same
    ///     connection was still unacknowledged. The mocked broker accepts them, unlike what the MQTT specification requires.
    /// </summary>
    internal IReadOnlyCollection<string> OutOfOrderAcknowledgments => _outOfOrderAcknowledgments;

    public IClientSession GetClientSession(string clientId)
    {
        lock (_sessionsLock)
        {
            return _sessions.Single(sessionPair => sessionPair.Key.StartsWith($"{clientId}|", StringComparison.Ordinal)).Value;
        }
    }

    public IReadOnlyList<MqttApplicationMessage> GetMessages(string topic, string? server = null)
    {
        lock (_messagesByTopicLock)
        {
            List<MqttApplicationMessage>? messages = _messagesByTopic.FirstOrDefault(messagesByTopicPair => messagesByTopicPair
                .Key.StartsWith($"{topic}|{server}", StringComparison.Ordinal)).Value;

            return messages == null ? [] : [.. messages];
        }
    }

    public void Connect(MockedMqttClient client)
    {
        Check.NotNull(client);

        if (client.Options == null)
            throw new InvalidOperationException("Client options not set.");

        MockedMqttClient? takenOverClient = null;

        lock (_sessionsLock)
        {
            // Like the broker, close the connection of the other client instance with the same client id (session takeover)
            if (TryGetClientSession(client, out ClientSession? session) && session.IsConnected)
            {
                takenOverClient = session.Client;
                session.Disconnect();

                // A session that doesn't outlive its connection ends with the connection that is taken over, so the new client gets
                // a clean one
                if (!session.IsPersistent)
                {
                    RemoveClientSession(session);
                    session = null;
                }
            }

            // Like the broker, discard the existing session when a clean session (MQTT 3.1.1) or a clean start (MQTT 5) is requested
            if (session != null && client.Options.CleanSession)
            {
                RemoveClientSession(session);
                session = null;
            }

            if (session == null)
            {
                session = new ClientSession(client, _outOfOrderAcknowledgments.Enqueue);
                _sessions.Add(GetClientSessionKey(client), session);
            }

            session.Connect(client, IsSessionPersistent(client.Options));
        }

        takenOverClient?.OnSessionTakenOver();
    }

    public void Disconnect(MockedMqttClient client)
    {
        Check.NotNull(client);

        if (client.Options == null)
            throw new InvalidOperationException("Client options not set.");

        lock (_sessionsLock)
        {
            // A client that lost the session to another client instance with the same client id has none
            if (client.OpenSession is not { } session)
                return;

            session.Disconnect();

            // The options of the connection that is closed decide whether the session outlives it, not the client's current ones
            if (!session.IsPersistent)
                RemoveClientSession(session);
        }
    }

    public void Subscribe(MockedMqttClient client, IReadOnlyCollection<string> topics)
    {
        Check.NotNull(topics);

        Subscribe(client, [.. topics.Select(topic => new MqttTopicFilter { Topic = topic })]);
    }

    public void Subscribe(MockedMqttClient client, IReadOnlyCollection<MqttTopicFilter> topicFilters)
    {
        lock (_sessionsLock)
        {
            if (!TryGetClientSession(client, out ClientSession? session) || session.Client != client)
                return;

            session.Subscribe(topicFilters);
        }
    }

    public void Unsubscribe(MockedMqttClient client, IReadOnlyCollection<string> topics)
    {
        lock (_sessionsLock)
        {
            if (!TryGetClientSession(client, out ClientSession? session) || session.Client != client)
                return;

            session.Unsubscribe(topics);
        }
    }

    public async ValueTask PublishAsync(MockedMqttClient client, MqttApplicationMessage message, MqttClientOptions clientOptions)
    {
        List<Receiver> receivers;

        lock (_sessionsLock)
        {
            if (!TryGetClientSession(client, out ClientSession? publisherSession) || !publisherSession.IsConnected || publisherSession.Client != client)
                throw new InvalidOperationException("The client is not connected.");

            receivers = GetReceivers(message, clientOptions);
        }

        StoreMessage(message, clientOptions);

        foreach (Receiver receiver in receivers)
        {
            // Like the broker, deliver with the lowest between the published QoS and the subscription QoS
            MqttQualityOfServiceLevel qualityOfServiceLevel = message.QualityOfServiceLevel < receiver.QualityOfServiceLevel
                ? message.QualityOfServiceLevel
                : receiver.QualityOfServiceLevel;

            await receiver.Session.PushAsync(message, qualityOfServiceLevel).ConfigureAwait(false);
        }
    }

    public async Task WaitUntilAllMessagesAreConsumedAsync(IReadOnlyCollection<string> topicNames, CancellationToken cancellationToken = default)
    {
        List<ParsedTopic> topicFilters = [.. topicNames.Select(topicName => new ParsedTopic(topicName))];

        if (cancellationToken.IsCancellationRequested)
            return;

        // Let the delay throw, so that a cancellation right after a delay elapsed doesn't end the wait as if completed
        while (true)
        {
            ClientSession[] sessions;

            lock (_sessionsLock)
            {
                sessions = [.. _sessions.Values];
            }

            if (sessions.All(session => (topicFilters.Count > 0
                                            ? topicFilters.TrueForAll(topicFilter => session.GetPendingMessagesCount(topicFilter) == 0)
                                            : session.GetPendingMessagesCount() == 0) ||
                                        !session.IsConnected))
            {
                return;
            }

            await _waitPollingDelay(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (_sessionsLock)
        {
            _sessions.Values.ForEach(session => session.Dispose());
        }
    }

    // Not to be used to find the session of a connected client, whose options can be modified after connecting
    private static string GetClientSessionKey(MockedMqttClient client) => $"{client.Options?.ClientId}|{client.Options?.ChannelOptions}";

    // Like the broker, keep the session after the disconnection only if it's persistent. In MQTT 5 it depends on the session expiry
    // interval only, since the clean session flag is the clean start flag. The expiry itself isn't simulated.
    private static bool IsSessionPersistent(MqttClientOptions options) =>
        options.ProtocolVersion >= MqttProtocolVersion.V500 ? options.SessionExpiryInterval > 0 : !options.CleanSession;

    private bool TryGetClientSession(MockedMqttClient client, [NotNullWhen(true)] out ClientSession? session) =>
        _sessions.TryGetValue(GetClientSessionKey(client), out session);

    private void RemoveClientSession(ClientSession session) =>
        _sessions.Remove(_sessions.Single(sessionPair => sessionPair.Value == session).Key);

    // Like a broker, delivers the message to each session with a matching subscription (a single copy for the overlapping subscriptions,
    // with the highest QoS among them) and, for each shared subscription, an additional copy to one of the sessions sharing it, picked
    // round-robin among the connected ones. Must be called holding the lock.
    private List<Receiver> GetReceivers(MqttApplicationMessage message, MqttClientOptions clientOptions)
    {
        List<Receiver> receivers = [];
        Dictionary<(string Group, string Topic), List<Receiver>> sharedSubscriptionReceivers = [];

        foreach (ClientSession session in _sessions.Values)
        {
            MqttQualityOfServiceLevel? qualityOfServiceLevel = null;

            foreach (Subscription subscription in session.GetMatchingSubscriptions(message, clientOptions))
            {
                if (subscription.SharedSubscriptionGroup == null)
                {
                    if (qualityOfServiceLevel == null || subscription.QualityOfServiceLevel > qualityOfServiceLevel)
                        qualityOfServiceLevel = subscription.QualityOfServiceLevel;
                }
                else
                {
                    sharedSubscriptionReceivers.GetOrAddDefault((subscription.SharedSubscriptionGroup, subscription.Topic))
                        .Add(new Receiver(session, subscription.QualityOfServiceLevel));
                }
            }

            if (qualityOfServiceLevel != null)
                receivers.Add(new Receiver(session, qualityOfServiceLevel.Value));
        }

        foreach (((string Group, string Topic) sharedSubscription, List<Receiver> sharingReceivers) in sharedSubscriptionReceivers)
        {
            // The messages are queued in a disconnected (persistent) session only if no session sharing the subscription is connected
            List<Receiver> candidates = sharingReceivers.Exists(receiver => receiver.Session.IsConnected)
                ? sharingReceivers.FindAll(receiver => receiver.Session.IsConnected)
                : sharingReceivers;

            (string? Broker, string Group, string Topic) indexKey =
                (clientOptions.ChannelOptions.ToString(), sharedSubscription.Group, sharedSubscription.Topic);
            int index = _sharedSubscriptionIndexes.GetValueOrDefault(indexKey) % candidates.Count;
            _sharedSubscriptionIndexes[indexKey] = index + 1;

            receivers.Add(candidates[index]);
        }

        return receivers;
    }

    private void StoreMessage(MqttApplicationMessage message, MqttClientOptions clientOptions)
    {
        lock (_messagesByTopicLock)
        {
            string topicKey = $"{message.Topic}|{clientOptions.ChannelOptions}";

            if (!_messagesByTopic.ContainsKey(topicKey))
                _messagesByTopic[topicKey] = [];

            _messagesByTopic[topicKey].Add(message);
        }
    }

    private readonly record struct Receiver(ClientSession Session, MqttQualityOfServiceLevel QualityOfServiceLevel);
}
