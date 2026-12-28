// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     The channel buffering the messages to be processed by one reader at a time. Unlike Kafka, MQTT can't seek: the channel outlives its
///     incarnations and keeps the messages that were read and not acknowledged yet (in the order they were received), for the next
///     incarnation to replay them from memory before reading any other message.
/// </summary>
/// <remarks>
///     The incarnations are started and ended by the <see cref="ConsumerChannelsManager" />, holding its lock.
/// </remarks>
internal class ConsumerChannel : ConsumerChannel<ConsumedApplicationMessage>
{
    private readonly System.Threading.Lock _messagesLock = new();

    // The messages read and neither acknowledged nor discarded yet, in the order they were received
    private readonly LinkedList<ConsumedApplicationMessage> _pendingMessages = [];

    // The messages that the current incarnation must replay, in the order they were received
    private readonly Queue<ConsumedApplicationMessage> _replayQueue = [];

    public ConsumerChannel(int capacity, int index, ISilverbackLogger logger)
        : base(capacity, index.ToString(CultureInfo.InvariantCulture), logger)
    {
    }

    /// <summary>
    ///     The state of a message after it was processed by the pipeline.
    /// </summary>
    public enum PendingState
    {
        /// <summary>
        ///     The message was committed or rolled back (or its acknowledgment failed).
        /// </summary>
        Resolved,

        /// <summary>
        ///     The message is pending and tracked by the sequence it was added to, which commits or rolls it back.
        /// </summary>
        Tracked,

        /// <summary>
        ///     The message is pending but no sequence tracks it, so nothing will commit it.
        /// </summary>
        Untracked
    }

    /// <summary>
    ///     Reads the next message to be processed: the oldest message to be replayed, if any, otherwise the next buffered message.
    /// </summary>
    /// <remarks>
    ///     The operation is canceled when the reading is stopping. The message taken from the buffer in the meantime is replayed by the
    ///     next incarnation.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The task result contains the message.
    /// </returns>
    public async ValueTask<ConsumedApplicationMessage> ReadNextAsync()
    {
        lock (_messagesLock)
        {
            ThrowIfStopping();

            if (_replayQueue.TryDequeue(out ConsumedApplicationMessage? replayedMessage))
            {
                replayedMessage.ResetForReplay();
                return replayedMessage;
            }
        }

        ConsumedApplicationMessage message = await ReadAsync().ConfigureAwait(false);

        lock (_messagesLock)
        {
            // Added before checking whether the reading is stopping, not to lose the message
            message.PendingNode = _pendingMessages.AddLast(message);
            ThrowIfStopping();

            return message;
        }
    }

    /// <summary>
    ///     Called by the reader after the message was processed by the pipeline, to move on while the message is still pending, leaving
    ///     its commit or rollback to the sequence it was added to.
    /// </summary>
    /// <param name="message">
    ///     The message that was processed.
    /// </param>
    /// <returns>
    ///     The <see cref="PendingState" /> of the message.
    /// </returns>
    public PendingState Defer(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            if (message.TaskCompletionSource.Task.IsCompleted)
                return PendingState.Resolved;

            message.IsDeferred = true;
            return message.IsTracked ? PendingState.Tracked : PendingState.Untracked;
        }
    }

    /// <summary>
    ///     Groups the chunks of a message, which are committed or rolled back together from now on.
    /// </summary>
    /// <param name="chunks">
    ///     The chunks, in the order they were received.
    /// </param>
    public void SetChunks(IReadOnlyList<ConsumedApplicationMessage> chunks)
    {
        lock (_messagesLock)
        {
            foreach (ConsumedApplicationMessage chunk in chunks)
            {
                chunk.Chunks = chunks;
            }
        }
    }

    /// <summary>
    ///     Gets the chunks that are committed or rolled back together with the specified message.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <returns>
    ///     The chunks, or only the message itself if it isn't grouped with others.
    /// </returns>
    public IReadOnlyList<ConsumedApplicationMessage> GetChunks(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            return message.Chunks;
        }
    }

    /// <summary>
    ///     Marks the message as tracked by the sequence it was added to.
    /// </summary>
    /// <param name="message">
    ///     The tracked message.
    /// </param>
    public void MarkTracked(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            message.Chunks.ForEach(chunk => chunk.IsTracked = true);
        }
    }

    /// <summary>
    ///     Marks the message committed with its sequence as being acknowledged, so that a rollback doesn't replay it while its
    ///     acknowledgment is in progress.
    /// </summary>
    /// <remarks>
    ///     A message scheduled for replay by a rollback (e.g. read after the rolled back sequence and committed while the
    ///     incarnation is ending) mustn't be acknowledged: it's processed and committed again by the replay, in the right order.
    /// </remarks>
    /// <param name="message">
    ///     The message to be acknowledged.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the message must be acknowledged, or <c>false</c> if it (or another chunk of the same message) is scheduled for
    ///     replay.
    /// </returns>
    public bool BeginAcknowledgment(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            // Marked already with another chunk of the same message
            if (message.IsAcknowledging)
                return true;

            if (message.Chunks.Any(chunk => chunk.IsReplayPending))
                return false;

            message.Chunks.ForEach(chunk => chunk.IsAcknowledging = true);
            return true;
        }
    }

    /// <summary>
    ///     Returns a value indicating whether the message is still pending, meaning that it was neither acknowledged nor discarded with
    ///     the session it was delivered by (see <see cref="Reset" />).
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the message is still pending, otherwise <c>false</c>.
    /// </returns>
    public bool IsPending(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            return IsPendingCore(message);
        }
    }

    /// <summary>
    ///     Gets the last delivery of each message read so far that would be replayed by an incarnation started now (see
    ///     <see cref="PrepareReplay" />).
    /// </summary>
    /// <returns>
    ///     The deliveries.
    /// </returns>
    public IReadOnlyCollection<Delivery> GetReplayedDeliveries()
    {
        lock (_messagesLock)
        {
            return
            [
                .. _pendingMessages
                    .Where(message => !message.IsAcknowledging)
                    .Select(message => message.Delivery)
                    .OfType<Delivery>()
            ];
        }
    }

    /// <summary>
    ///     Removes the message after it was acknowledged and completes its task.
    /// </summary>
    /// <param name="message">
    ///     The acknowledged message.
    /// </param>
    public void Acknowledged(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            RemoveCore(message);
            message.TaskCompletionSource.TrySetResult(true);
        }
    }

    /// <summary>
    ///     Faults the task of the message whose acknowledgment failed.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <param name="exception">
    ///     The exception.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the reader is still waiting for the pipeline to process the message and therefore observes the failure, or
    ///     <c>false</c> if the reader moved on.
    /// </returns>
    public bool FailAcknowledgment(ConsumedApplicationMessage message, Exception exception)
    {
        lock (_messagesLock)
        {
            message.TaskCompletionSource.TrySetException(exception);
            return !message.IsDeferred;
        }
    }

    /// <summary>
    ///     Marks the rolled back messages to be replayed by the next incarnation. Like a seek, the later messages are replayed as well, to
    ///     preserve the order. The incarnation must be ending already.
    /// </summary>
    /// <remarks>
    ///     The next incarnation replays all the pending messages anyway (see <see cref="PrepareReplay" />). The marked ones can't be
    ///     acknowledged by the processing that is still running.
    /// </remarks>
    /// <param name="messages">
    ///     The messages to be rolled back.
    /// </param>
    public void MarkForReplay(IEnumerable<ConsumedApplicationMessage> messages)
    {
        lock (_messagesLock)
        {
            long fromPosition = messages.Min(message => message.Position);

            for (LinkedListNode<ConsumedApplicationMessage>? node = _pendingMessages.Last;
                 node != null && node.Value.Position >= fromPosition;
                 node = node.Previous)
            {
                // Committed with its sequence already: it's still pending only until acknowledged
                if (node.Value.IsAcknowledging)
                    continue;

                // A message is replayed from its first chunk
                fromPosition = Math.Min(fromPosition, node.Value.Chunks[0].Position);

                node.Value.IsReplayPending = true;
                node.Value.TaskCompletionSource.TrySetResult(false);
            }
        }
    }

    /// <summary>
    ///     Schedules all the pending messages to be replayed by the incarnation about to be started. Never a message being acknowledged,
    ///     which would be acknowledged twice.
    /// </summary>
    public void PrepareReplay()
    {
        lock (_messagesLock)
        {
            _replayQueue.Clear();

            foreach (ConsumedApplicationMessage message in _pendingMessages)
            {
                if (message.IsAcknowledging)
                {
                    // The reader that was processing it is gone, and won't observe the failure of the acknowledgment
                    message.IsDeferred = true;
                    continue;
                }

                message.IsReplayPending = true;
                _replayQueue.Enqueue(message);
            }
        }
    }

    /// <inheritdoc cref="ConsumerChannel{T}.Reset" />
    public override void Reset()
    {
        base.Reset();

        // The pending messages belong to the disconnected session and are replayed by the broker
        lock (_messagesLock)
        {
            foreach (ConsumedApplicationMessage message in _pendingMessages)
            {
                message.PendingNode = null;
            }

            _pendingMessages.Clear();
            _replayQueue.Clear();
        }
    }

    private bool IsPendingCore(ConsumedApplicationMessage message) => message.PendingNode?.List == _pendingMessages;

    private void RemoveCore(ConsumedApplicationMessage message)
    {
        if (!IsPendingCore(message))
            return;

        _pendingMessages.Remove(message.PendingNode!);
        message.PendingNode = null;
    }

    private void ThrowIfStopping()
    {
        if (IsReadingStopping)
            throw new OperationCanceledException("The reading is stopping.", ReadCancellationToken);
    }
}
