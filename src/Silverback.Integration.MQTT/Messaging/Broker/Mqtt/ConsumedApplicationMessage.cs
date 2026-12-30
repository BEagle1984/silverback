// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Protocol;

namespace Silverback.Messaging.Broker.Mqtt;

internal sealed class ConsumedApplicationMessage
{
    private readonly MqttApplicationMessageReceivedEventArgs _eventArgs;

    public ConsumedApplicationMessage(MqttApplicationMessageReceivedEventArgs eventArgs, ConsumerChannel channel, long position)
    {
        _eventArgs = eventArgs;
        Channel = channel;
        Position = position;
        Id = Guid.NewGuid().ToString("N");
    }

    public string Id { get; }

    public MqttApplicationMessage ApplicationMessage => _eventArgs.ApplicationMessage;

    public ushort PacketIdentifier => _eventArgs.PacketIdentifier;

    /// <summary>
    ///     Gets a value indicating whether the broker waits for the message to be acknowledged (QoS 1 and 2).
    /// </summary>
    public bool IsAcknowledgmentRequired => ApplicationMessage.QualityOfServiceLevel != MqttQualityOfServiceLevel.AtMostOnce;

    /// <summary>
    ///     Gets the channel the message was written to. The message is always processed and replayed by this channel.
    /// </summary>
    public ConsumerChannel Channel { get; }

    /// <summary>
    ///     Gets the position of the message in the order it was received, which is also the order of the messages in its channel.
    /// </summary>
    public long Position { get; }

    /// <summary>
    ///     Gets or sets a value indicating whether the message was committed or skipped. It's acknowledged once all the messages received
    ///     before it by the same session are resolved too. Guarded by the lock of the <see cref="ConsumerChannelsManager" />.
    /// </summary>
    public bool IsResolved { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the message must be read again: it was rolled back, or the next incarnation is about
    ///     to replay it. It can't be resolved until then. Guarded by the lock of the <see cref="ConsumerChannelsManager" />.
    /// </summary>
    public bool IsReplayPending { get; set; }

    public Task AcknowledgeAsync(CancellationToken cancellationToken) => _eventArgs.AcknowledgeAsync(cancellationToken);
}
