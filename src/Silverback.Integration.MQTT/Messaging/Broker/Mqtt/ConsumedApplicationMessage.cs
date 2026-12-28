// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;

namespace Silverback.Messaging.Broker.Mqtt;

internal sealed class ConsumedApplicationMessage
{
    private readonly MqttApplicationMessageReceivedEventArgs _eventArgs;

    private int _acknowledgmentsCount;

    public ConsumedApplicationMessage(MqttApplicationMessageReceivedEventArgs eventArgs, ConsumerChannel channel, long position)
    {
        _eventArgs = eventArgs;
        Channel = channel;
        Position = position;
        Id = Guid.NewGuid().ToString("N");
        Chunks = [this];
    }

    public string Id { get; }

    public MqttApplicationMessage ApplicationMessage => _eventArgs.ApplicationMessage;

    /// <summary>
    ///     Gets the channel the message was written to. The message is always processed and replayed by this channel.
    /// </summary>
    public ConsumerChannel Channel { get; }

    /// <summary>
    ///     Gets the position of the message in the order it was received, which is also the order of the messages in its channel.
    /// </summary>
    public long Position { get; }

    /// <summary>
    ///     Gets the task completed when the message is committed (<c>true</c>) or rolled back (<c>false</c>), or faulted when it can't be
    ///     acknowledged. It is replaced every time the message is read again to be replayed.
    /// </summary>
    public TaskCompletionSource<bool> TaskCompletionSource { get; private set; } = CreateTaskCompletionSource();

    /// <summary>
    ///     Gets or sets a value indicating whether the message must be read again: it was rolled back, or the next incarnation is about
    ///     to replay it. It can't be acknowledged until then. Guarded by the messages lock.
    /// </summary>
    public bool IsReplayPending { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the reader moved on while the message is still pending, so that no reader observes the
    ///     outcome of its acknowledgment: its commit or rollback is left to the sequence it was added to (e.g. a batch) or to the last
    ///     chunk of its message, or it was still being acknowledged when its incarnation ended. Guarded by the messages lock.
    /// </summary>
    public bool IsDeferred { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the message was added to a sequence, which tracks its identifier and therefore commits
    ///     or rolls it back. Guarded by the messages lock.
    /// </summary>
    public bool IsTracked { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the message is being acknowledged, after being committed with its sequence. It's still
    ///     pending until acknowledged, but must not be replayed anymore. Guarded by the messages lock.
    /// </summary>
    public bool IsAcknowledging { get; set; }

    /// <summary>
    ///     Gets or sets the chunks of the same message, in the order they were received, which are committed or rolled back together. It
    ///     contains only this message until its chunks are grouped (see <see cref="ConsumerChannel.SetChunks" />). Guarded by the messages
    ///     lock.
    /// </summary>
    public IReadOnlyList<ConsumedApplicationMessage> Chunks { get; set; }

    /// <summary>
    ///     Gets or sets the incarnation of the channel that is processing the message, or <c>null</c> if it wasn't read yet. Set by the
    ///     reader each time it takes the message.
    /// </summary>
    public ChannelIncarnation? Incarnation { get; set; }

    /// <summary>
    ///     Gets or sets the node of the message in the list of the pending messages of its channel, or <c>null</c> if it was acknowledged
    ///     or discarded. Guarded by the messages lock.
    /// </summary>
    public LinkedListNode<ConsumedApplicationMessage>? PendingNode { get; set; }

    /// <summary>
    ///     Gets or sets the delivery tracked by the <see cref="DeliveryLedger" /> of the incarnation that read the message last, i.e. a new
    ///     one each time that the message is replayed. The ledger must not reference this instance, since it can outlive the acknowledgment.
    /// </summary>
    public Delivery? Delivery { get; set; }

    /// <summary>
    ///     Records that the message is about to be acknowledged. Used only to check that it's acknowledged once.
    /// </summary>
    /// <returns>
    ///     <c>true</c> if it's the first acknowledgment, otherwise <c>false</c>.
    /// </returns>
    public bool TryRecordAcknowledgment() => Interlocked.Increment(ref _acknowledgmentsCount) == 1;

    public Task AcknowledgeAsync(CancellationToken cancellationToken) => _eventArgs.AcknowledgeAsync(cancellationToken);

    /// <summary>
    ///     Prepares the message to be processed again. Called under the messages lock.
    /// </summary>
    public void ResetForReplay()
    {
        IsReplayPending = false;
        IsDeferred = false;
        IsTracked = false;
        Chunks = [this];
        TaskCompletionSource = CreateTaskCompletionSource();
    }

    // The continuations must never run under the messages lock, which is held while completing the task
    private static TaskCompletionSource<bool> CreateTaskCompletionSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
