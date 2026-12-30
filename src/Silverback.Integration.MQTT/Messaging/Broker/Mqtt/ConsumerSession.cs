// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     A connection to the broker, as seen by the consumer. It sends the acknowledgments in the order in which the messages were received, each
///     one as soon as the message and all the previous ones are resolved.
/// </summary>
/// <remarks>
///     It's unrelated to the MQTT session kept by the broker, which can outlive the connection. Its state is guarded by the lock of the
///     <see cref="ConsumerChannelsManager" />, which the methods with the <c>Core</c> suffix require to be held.
/// </remarks>
internal sealed class ConsumerSession
{
    private readonly System.Threading.Lock _stateLock;

    private readonly TimeSpan _acknowledgmentTimeout;

    private readonly Action<ConsumerSession, ConsumedApplicationMessage, Exception> _onAcknowledgmentFailed;

    // The messages to be acknowledged, in the order they were received
    private readonly LinkedList<ConsumedApplicationMessage> _unacknowledged = [];

    private readonly Dictionary<ushort, LinkedListNode<ConsumedApplicationMessage>> _nodes = [];

    private bool _isSending;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ConsumerSession" /> class.
    /// </summary>
    /// <param name="number">
    ///     The number of the connection (see <see cref="IMqttClientWrapper.SessionOpening" />).
    /// </param>
    /// <param name="stateLock">
    ///     The lock that guards the state of the session.
    /// </param>
    /// <param name="acknowledgmentTimeout">
    ///     The maximum time to wait for an acknowledgment to be sent.
    /// </param>
    /// <param name="onAcknowledgmentFailed">
    ///     The function to be called when an acknowledgment couldn't be sent, without holding the lock. It must end the session, since nothing
    ///     else is sent.
    /// </param>
    public ConsumerSession(
        int number,
        System.Threading.Lock stateLock,
        TimeSpan acknowledgmentTimeout,
        Action<ConsumerSession, ConsumedApplicationMessage, Exception> onAcknowledgmentFailed)
    {
        Number = number;
        _stateLock = stateLock;
        _acknowledgmentTimeout = acknowledgmentTimeout;
        _onAcknowledgmentFailed = onAcknowledgmentFailed;
    }

    /// <summary>
    ///     Gets or sets the number of the connection. It changes when an attempt to connect fails, since nothing was received until then.
    /// </summary>
    public int Number { get; set; }

    /// <summary>
    ///     Gets a value indicating whether the session ended. It's never reset.
    /// </summary>
    public bool IsEnded { get; private set; }

    /// <summary>
    ///     Gets the processing token that was canceled when the session ended.
    /// </summary>
    public CancellationToken ProcessingToken { get; private set; }

    /// <summary>
    ///     Gets a <see cref="Task" /> that completes when all the processing found by the end of the session is completed.
    /// </summary>
    public Task Processing { get; private set; } = Task.CompletedTask;

    /// <summary>
    ///     Gets the last started <see cref="Task" /> sending the acknowledgments. It never waits for the processing.
    /// </summary>
    public Task Sending { get; private set; } = Task.CompletedTask;

    /// <summary>
    ///     Checks whether the broker sent a message again that wasn't acknowledged yet, and that must be ignored. The content is compared
    ///     too, since a broker can set the DUP flag of a new message whose packet identifier is reused.
    /// </summary>
    /// <param name="packetIdentifier">
    ///     The packet identifier of the message.
    /// </param>
    /// <param name="applicationMessage">
    ///     The received message.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the message was sent again, otherwise <c>false</c>.
    /// </returns>
    public bool IsResentCore(ushort packetIdentifier, MqttApplicationMessage applicationMessage) =>
        applicationMessage.Dup &&
        _nodes.TryGetValue(packetIdentifier, out LinkedListNode<ConsumedApplicationMessage>? node) &&
        HasSameContent(node.Value.ApplicationMessage, applicationMessage);

    /// <summary>
    ///     Adds a received message, to be acknowledged after the previous ones. If another message has the same packet identifier, the broker
    ///     doesn't expect its acknowledgment anymore.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    public void AddCore(ConsumedApplicationMessage message)
    {
        if (_nodes.TryGetValue(message.PacketIdentifier, out LinkedListNode<ConsumedApplicationMessage>? olderNode))
            _unacknowledged.Remove(olderNode);

        _nodes[message.PacketIdentifier] = _unacknowledged.AddLast(message);

        // The older message might have been holding back the next ones
        AcknowledgeResolvedCore();
    }

    /// <summary>
    ///     Starts sending the acknowledgments that are due on another thread, without waiting: the ones of the resolved messages that don't
    ///     follow an unresolved one.
    /// </summary>
    public void AcknowledgeResolvedCore()
    {
        if (_isSending || !IsAcknowledgmentDueCore())
            return;

        _isSending = true;
        Sending = DetachedTask.RunAsync(SendAcknowledgmentsAsync);
    }

    /// <summary>
    ///     Ends the session, if it's not ended yet. No other acknowledgment is sent from now on.
    /// </summary>
    /// <param name="processing">
    ///     A <see cref="Task" /> that completes when all the processing of the session is completed.
    /// </param>
    /// <param name="processingToken">
    ///     The processing token that was canceled.
    /// </param>
    public void EndCore(Task processing, CancellationToken processingToken)
    {
        IsEnded = true;
        Processing = processing;
        ProcessingToken = processingToken;

        _unacknowledged.Clear();
        _nodes.Clear();
    }

    private static bool HasSameContent(MqttApplicationMessage message, MqttApplicationMessage otherMessage) =>
        message.Topic == otherMessage.Topic &&
        message.Payload.Length == otherMessage.Payload.Length &&
        message.Payload.ToArray().AsSpan().SequenceEqual(otherMessage.Payload.ToArray());

    private bool IsAcknowledgmentDueCore() => _unacknowledged.First is { Value.IsResolved: true };

    // At most one is running, so that the acknowledgments are never reordered
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Forwarded")]
    private async Task SendAcknowledgmentsAsync()
    {
        while (TryTakeNext(out ConsumedApplicationMessage? message))
        {
            try
            {
                using CancellationTokenSource timeoutCancellationTokenSource = new(_acknowledgmentTimeout);
                await message.AcknowledgeAsync(timeoutCancellationTokenSource.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Still marked as sending, for nothing to be sent past the failed acknowledgment before the session is ended
                _onAcknowledgmentFailed.Invoke(this, message, ex);
                return;
            }
        }
    }

    private bool TryTakeNext([NotNullWhen(true)] out ConsumedApplicationMessage? message)
    {
        lock (_stateLock)
        {
            if (!IsAcknowledgmentDueCore())
            {
                _isSending = false;
                message = null;
                return false;
            }

            // Removed before sending the acknowledgment: the broker can reuse the packet identifier as soon as it receives it
            message = _unacknowledged.First!.Value;
            _unacknowledged.RemoveFirst();
            _nodes.Remove(message.PacketIdentifier);
            return true;
        }
    }
}
