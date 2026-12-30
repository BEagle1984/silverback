// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt.Mocks;

internal sealed class ClientSession : IDisposable, IClientSession
{
    private readonly Channel<PendingMessage> _channel = Channel.CreateUnbounded<PendingMessage>();

    private readonly List<Subscription> _subscriptions = [];

    private readonly System.Threading.Lock _subscriptionsLock = new();

    private readonly ConcurrentDictionary<string, int> _pendingMessagesCountByTopic = new();

    // Synchronizes the delivery and acknowledgment of the messages with the disconnection
    private readonly System.Threading.Lock _deliveryLock = new();

    // The messages delivered during the current connection and not acknowledged yet, in delivery order
    private readonly List<PendingMessage> _unacknowledgedMessages = [];

    // The QoS 1 and 2 messages delivered during a previous connection and not acknowledged, to be redelivered in order before the
    // messages in the channel
    private readonly List<PendingMessage> _messagesToRedeliver = [];

    private readonly MqttPacketIdentifierProvider _packetIdentifierProvider = new();

    // The packet identifiers of the messages that were delivered and not acknowledged yet
    private readonly HashSet<ushort> _packetIdentifiersInUse = [];

    private readonly Action<string> _onOutOfOrderAcknowledgment;

    private int _pendingMessagesCount;

    // Identifies the current connection, to ignore the acknowledgments of the deliveries made during a previous one
    private int _connectionIndex;

    private CancellationTokenSource _readCancellationTokenSource = new();

    public ClientSession(MockedMqttClient client, Action<string> onOutOfOrderAcknowledgment)
    {
        Client = Check.NotNull(client);
        _onOutOfOrderAcknowledgment = Check.NotNull(onOutOfOrderAcknowledgment);
    }

    // The client owning the current (or last) connection. It changes when another client instance connects with the same client id.
    public MockedMqttClient Client { get; private set; }

    public bool IsConnected => Client.OpenSession == this;

    // Whether the session outlives the current (or last) connection, according to the options it was established with
    public bool IsPersistent { get; private set; }

    public void Connect(MockedMqttClient client, bool isPersistent)
    {
        if (IsConnected)
            return;

        Client = Check.NotNull(client);
        IsPersistent = isPersistent;

        if (_readCancellationTokenSource.IsCancellationRequested)
            _readCancellationTokenSource = new CancellationTokenSource();

        int connectionIndex;

        lock (_deliveryLock)
        {
            connectionIndex = _connectionIndex;
        }

        CancellationToken cancellationToken = _readCancellationTokenSource.Token;

        client.OnConnectionOpened(this, () => ReadChannelAsync(client, connectionIndex, cancellationToken));
    }

    public void Disconnect()
    {
        if (!IsConnected)
            return;

        Client.OnConnectionClosed();

        _readCancellationTokenSource.Cancel();

        lock (_deliveryLock)
        {
            _connectionIndex++;

            // Like the broker, redeliver the unacknowledged QoS 1 and 2 messages first when the session is resumed. They precede the
            // messages still to be redelivered, which weren't delivered again during this connection.
            _messagesToRedeliver.InsertRange(
                0,
                _unacknowledgedMessages.Where(message => message.RequiresAcknowledgment));

            // A QoS 0 delivery is never redelivered: the message is lost and no longer pending
            _unacknowledgedMessages
                .Where(message => !message.RequiresAcknowledgment)
                .ForEach(RemovePendingMessage);

            _unacknowledgedMessages.Clear();
        }
    }

    public void Subscribe(IReadOnlyCollection<MqttTopicFilter> topicFilters)
    {
        lock (_subscriptionsLock)
        {
            foreach (MqttTopicFilter topicFilter in topicFilters)
            {
                if (Client.Options == null)
                    throw new InvalidOperationException("Client.Options is null");

                Subscription subscription = new(Client.Options, topicFilter.Topic, topicFilter.QualityOfServiceLevel);
                int index = _subscriptions.FindIndex(existingSubscription => existingSubscription.Filter == topicFilter.Topic);

                // Like the broker, replace the existing subscription with the same topic filter
                if (index >= 0)
                    _subscriptions[index] = subscription;
                else
                    _subscriptions.Add(subscription);
            }
        }
    }

    public void Unsubscribe(IReadOnlyCollection<string> topics)
    {
        lock (_subscriptionsLock)
        {
            foreach (Subscription subscription in _subscriptions.Where(subscription => topics.Contains(subscription.Filter)).ToArray())
            {
                _subscriptions.Remove(subscription);
            }
        }
    }

    // A copy, so that the lock isn't held while the caller enumerates it
    public IReadOnlyList<Subscription> GetMatchingSubscriptions(MqttApplicationMessage message, MqttClientOptions clientOptions)
    {
        lock (_subscriptionsLock)
        {
            return [.. _subscriptions.Where(subscription => subscription.IsMatch(message, clientOptions))];
        }
    }

    // Counted before writing, since the message could otherwise be handled and acknowledged before being counted
    public async ValueTask PushAsync(MqttApplicationMessage message, MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        Interlocked.Increment(ref _pendingMessagesCount);
        _pendingMessagesCountByTopic.AddOrUpdate(
            message.Topic,
            _ => 1,
            (_, count) => count + 1);

        await _channel.Writer.WriteAsync(new PendingMessage(message, qualityOfServiceLevel)).ConfigureAwait(false);
    }

    public int GetPendingMessagesCount() => _pendingMessagesCount;

    public int GetPendingMessagesCount(string topicName) =>
        _pendingMessagesCountByTopic.GetValueOrDefault(topicName, 0);

    // Counts the pending messages of the topics matching the topic filter (a topic name or a wildcard or shared subscription)
    public int GetPendingMessagesCount(ParsedTopic topicFilter) =>
        _pendingMessagesCountByTopic
            .Where(pair => topicFilter.IsMatch(pair.Key))
            .Sum(pair => pair.Value);

    public void Dispose()
    {
        Disconnect();

        _readCancellationTokenSource.Dispose();
    }

    // Called by the reader of the specified connection with the message it read
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Thrown by the user code")]
    internal async Task DeliverAsync(MockedMqttClient client, PendingMessage message, int connectionIndex)
    {
        MqttApplicationMessage applicationMessage;

        // Don't deliver a message through a closed connection, since it's already queued for redelivery (QoS 1 and 2) or lost (QoS 0).
        // This narrows the window between the read and the delivery, without closing it.
        lock (_deliveryLock)
        {
            if (connectionIndex != _connectionIndex)
                return;

            PreparePacket(message);

            // Each delivery has its own application message, since the handlers can modify it
            applicationMessage = MqttApplicationMessageFactory.Create(message.Packet);
        }

        MqttApplicationMessageReceivedEventArgs eventArgs = new(
            client.Options?.ClientId,
            applicationMessage,
            message.Packet,
            (args, _) =>
            {
                OnMessageProcessed(message, connectionIndex, args.ProcessingFailed);
                return Task.CompletedTask;
            });

        try
        {
            await client.HandleMessageReceivedAsync(eventArgs).ConfigureAwait(false);

            if (eventArgs.AutoAcknowledge)
                OnMessageProcessed(message, connectionIndex, eventArgs.ProcessingFailed);
        }
        catch (Exception)
        {
            // Like MQTTnet, go on with the next message. The failed one stays unacknowledged, or is lost if QoS 0.
            OnMessageProcessed(message, connectionIndex, isFailed: true);
        }
    }

    // Must be called holding the lock, once per delivery
    private void PreparePacket(PendingMessage message)
    {
        // Only a message that was already delivered has a packet identifier, which the broker uses again to redeliver it
        if (message.Packet.PacketIdentifier > 0)
            message.Packet.Dup = true;
        else if (message.RequiresAcknowledgment)
            message.Packet.PacketIdentifier = GetPacketIdentifier();
    }

    // Must be called holding the lock
    private ushort GetPacketIdentifier()
    {
        ushort packetIdentifier;

        // Share the identifiers only if they are all in use: a real broker would instead hold back the messages in excess
        do
        {
            packetIdentifier = _packetIdentifierProvider.GetNextPacketIdentifier();
        }
        while (!_packetIdentifiersInUse.Add(packetIdentifier) && _packetIdentifiersInUse.Count < ushort.MaxValue);

        return packetIdentifier;
    }

    private async Task ReadChannelAsync(MockedMqttClient client, int connectionIndex, CancellationToken cancellationToken)
    {
        while (await TryReadNextMessageAsync(connectionIndex, cancellationToken).ConfigureAwait(false) is { } message)
        {
            await DeliverAsync(client, message, connectionIndex).ConfigureAwait(false);
        }
    }

    // Reads the next message under the lock, so that a delivery can't overlap with the disconnection and get lost
    private async Task<PendingMessage?> TryReadNextMessageAsync(int connectionIndex, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_deliveryLock)
            {
                if (connectionIndex != _connectionIndex)
                    return null;

                if (TryDequeueMessage(out PendingMessage? message))
                {
                    _unacknowledgedMessages.Add(message);
                    return message;
                }
            }

            try
            {
                // The channel is never completed, so the wait only ends when a message is written or the read is canceled
                await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    // Must be called holding the lock
    private bool TryDequeueMessage([NotNullWhen(true)] out PendingMessage? message)
    {
        if (_messagesToRedeliver.Count > 0)
        {
            message = _messagesToRedeliver[0];
            _messagesToRedeliver.RemoveAt(0);
            return true;
        }

        return _channel.Reader.TryRead(out message);
    }

    private void OnMessageProcessed(PendingMessage message, int connectionIndex, bool isFailed)
    {
        // Like MQTTnet, don't acknowledge a message whose processing failed. A QoS 0 message needs no acknowledgment and is lost instead.
        if (isFailed && message.RequiresAcknowledgment)
            return;

        PendingMessage? firstUnacknowledgedMessage;

        lock (_deliveryLock)
        {
            firstUnacknowledgedMessage = _unacknowledgedMessages.Find(unacknowledgedMessage => unacknowledgedMessage.RequiresAcknowledgment);

            // Ignore the acknowledgment sent after the connection is closed: the message will be redelivered (QoS 1 and 2) or was lost and
            // is no longer pending already (QoS 0). MQTTnet would instead send it through the new connection, if the client reconnected.
            if (connectionIndex != _connectionIndex || !_unacknowledgedMessages.Remove(message))
                return;

            _packetIdentifiersInUse.Remove(message.Packet.PacketIdentifier);
        }

        if (message.RequiresAcknowledgment && message != firstUnacknowledgedMessage)
        {
            _onOutOfOrderAcknowledgment.Invoke(
                $"The message {message.Packet.PacketIdentifier} from {message.Packet.Topic} was acknowledged by {Client.Options!.ClientId} " +
                $"before the message {firstUnacknowledgedMessage!.Packet.PacketIdentifier} from {firstUnacknowledgedMessage.Packet.Topic}.");
        }

        RemovePendingMessage(message);
    }

    private void RemovePendingMessage(PendingMessage message)
    {
        Interlocked.Decrement(ref _pendingMessagesCount);
        _pendingMessagesCountByTopic.AddOrUpdate(
            message.Packet.Topic,
            _ => 0,
            (_, count) => count - 1);
    }

    // A class and not a record, since the same message can be pushed twice to the session (for a plain and a shared subscription)
    internal sealed class PendingMessage
    {
        public PendingMessage(MqttApplicationMessage applicationMessage, MqttQualityOfServiceLevel qualityOfServiceLevel)
        {
            // A copy (sharing the lists and the payload), since the publisher can reuse its message after publishing it
            Packet = MqttPublishPacketFactory.Create(applicationMessage);
            Packet.QualityOfServiceLevel = qualityOfServiceLevel;
            Packet.Dup = false;
        }

        // Its quality of service is the one of the delivery, the lowest between the published one and the subscription one
        public MqttPublishPacket Packet { get; }

        // A QoS 0 message is neither acknowledged nor redelivered
        public bool RequiresAcknowledgment => Packet.QualityOfServiceLevel > MqttQualityOfServiceLevel.AtMostOnce;
    }
}
