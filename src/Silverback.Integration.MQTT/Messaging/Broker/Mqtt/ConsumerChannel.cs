// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     The channel buffering the messages to be processed by one reader. Unlike Kafka, MQTT can't seek: the channel keeps the messages
///     that were read and not acknowledged yet (in the order they were received) and replays them from memory when they are rolled back.
/// </summary>
internal class ConsumerChannel : ConsumerChannel<ConsumedApplicationMessage>
{
    private readonly System.Threading.Lock _messagesLock = new();

    // The messages read and neither acknowledged nor discarded yet, in the order they were received
    private readonly LinkedList<ConsumedApplicationMessage> _pendingMessages = [];

    private ConsumedApplicationMessage? _currentMessage; // The message being processed by the reader

    private int _replayPendingCount; // The number of pending messages to be replayed

    // Incremented under the lock by the rollbacks, cleared under the lock by a stop and decremented with Interlocked by the restart: while
    // the restart is pending the reader must stop. It's read without Volatile, since no read relies on its order with other fields: the
    // reader takes the messages under the lock, the restart reads it after the rollback that requested it, and the sequencer after
    // awaiting the rolled back sequence.
    private int _restartRequestsCount;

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
    ///     Gets a value indicating whether a rollback requested to restart the reader. The reader must stop processing until it's
    ///     restarted, not to process the messages to be replayed (or the later messages) in a sequence that the restart would abort.
    /// </summary>
    public bool IsRestartPending => _restartRequestsCount > 0;

    // The rollback requests the restart, which cancels the reading only later: a message waiting for the rolled back sequence must not
    // start a new one in the meantime, which would process it before it's replayed
    public override bool IsReadingStopping => base.IsReadingStopping || IsRestartPending;

    // The replayed messages start their sequences again in the restarted reader, with the same ids (e.g., the custom sequences)
    protected override bool IsSequenceStoreReplacedOnRestart => true;

    /// <summary>
    ///     Reads the next message to be processed: the oldest message to be replayed, if any, otherwise the next buffered message.
    /// </summary>
    /// <remarks>
    ///     The operation is canceled while a restart of the reader is pending.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The task result contains the message.
    /// </returns>
    public async ValueTask<ConsumedApplicationMessage> ReadNextAsync()
    {
        lock (_messagesLock)
        {
            ThrowIfRestartPendingCore();

            if (TryTakeReplayCore(out ConsumedApplicationMessage? replayMessage))
                return replayMessage;
        }

        ConsumedApplicationMessage message = await ReadAsync().ConfigureAwait(false);

        lock (_messagesLock)
        {
            message.PendingNode = _pendingMessages.AddLast(message);

            // A rollback may have requested a replay (or a restart) while waiting: the older messages must be processed first
            if (IsRestartPending)
            {
                SetReplayPendingCore(message);

                // Doesn't throw only if a concurrent restart removed the requests in the meantime, and the replay is then taken below
                ThrowIfRestartPendingCore();
            }

            if (TryTakeReplayCore(out ConsumedApplicationMessage? replayMessage))
            {
                SetReplayPendingCore(message);
                return replayMessage;
            }

            _currentMessage = message;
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
    /// <param name="replayCount">
    ///     The number of times the message was replayed, which identifies the processing attempt.
    /// </param>
    /// <returns>
    ///     The <see cref="PendingState" /> of the message.
    /// </returns>
    public PendingState Defer(ConsumedApplicationMessage message, out int replayCount)
    {
        lock (_messagesLock)
        {
            replayCount = message.ReplayCount;

            if (message.TaskCompletionSource.Task.IsCompleted || message.IsReplayPending)
                return PendingState.Resolved;

            message.IsDeferred = true;
            return message.IsTracked ? PendingState.Tracked : PendingState.Untracked;
        }
    }

    /// <summary>
    ///     Called by the reader to move on from a chunk whose message isn't complete yet, unless it was rolled back in the meantime. The
    ///     chunk stays pending until its message is committed or rolled back (see <see cref="SetChunks" />), or until the reading ends.
    /// </summary>
    /// <param name="message">
    ///     The chunk.
    /// </param>
    public void DeferBuffered(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            if (message.IsReplayPending)
                return;

            message.IsDeferred = true;
            message.IsBuffered = true;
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
                chunk.IsBuffered = false;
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
    ///     Returns a value indicating whether the message is still pending and untracked in the specified processing attempt, meaning
    ///     that it was neither committed, rolled back nor read again to be replayed.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <param name="replayCount">
    ///     The replay count returned by <see cref="Defer" />.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the message is still pending and untracked, otherwise <c>false</c>.
    /// </returns>
    public bool IsStillUntracked(ConsumedApplicationMessage message, int replayCount)
    {
        lock (_messagesLock)
        {
            return IsPendingCore(message) && message.ReplayCount == replayCount &&
                   message is { IsReplayPending: false, IsTracked: false, TaskCompletionSource.Task.IsCompleted: false };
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
    ///     Puts back a message taken by a stopping reader, so that it's processed again when the reader restarts, unless it was
    ///     committed (or is being acknowledged) or rolled back already.
    /// </summary>
    /// <param name="message">
    ///     The message to put back.
    /// </param>
    public void PutBack(ConsumedApplicationMessage message)
    {
        lock (_messagesLock)
        {
            if (IsPendingCore(message))
                message.Chunks.ForEach(PutBackCore);
        }
    }

    /// <summary>
    ///     Marks the message committed with its sequence as being acknowledged, so that a rollback doesn't replay it while its
    ///     acknowledgment is in progress.
    /// </summary>
    /// <remarks>
    ///     A message scheduled for replay by a rollback (e.g. read after the rolled back sequence and committed by a sequence started
    ///     before the reader restarted) mustn't be acknowledged: it's processed and committed again by the replay, in the right order.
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
            return _currentMessage == message && !message.IsDeferred;
        }
    }

    /// <summary>
    ///     Rolls back the specified messages, scheduling them to be replayed. Like a seek, the later messages are replayed as well, to
    ///     preserve the order. The incomplete chunked messages are always replayed from their first chunk, since the restarted reader
    ///     collects their chunks again.
    /// </summary>
    /// <param name="messages">
    ///     The messages to be rolled back.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the reader must be restarted and the caller must perform the restart, or <c>false</c> if nothing was rolled
    ///     back, the rolled back message is the one being processed by the reader (which reads it again right away), the reader is
    ///     stopping (and replays the messages when restarted) or a restart is pending already.
    /// </returns>
    public bool Rollback(IReadOnlyCollection<ConsumedApplicationMessage> messages)
    {
        lock (_messagesLock)
        {
            // The messages of a reset channel belong to the disconnected session
            ConsumedApplicationMessage[] currentMessages = [.. messages.Where(IsPendingCore)];

            if (currentMessages.Length == 0)
                return false;

            // The chunks of the incomplete messages are always replayed, since the restarted reader collects them again
            currentMessages = [.. currentMessages, .. _pendingMessages.Where(message => message.IsBuffered)];

            // The reader observes the rollback of the message it's processing and reads it again, as long as no later message was read.
            // A message tracked by a sequence is rolled back with its sequence (even before the reader moves on), which requires the
            // restart to abort the sequence and replay its other messages.
            bool isObservedByReader = currentMessages.Length == 1 && _currentMessage == currentMessages[0] &&
                                      !currentMessages[0].IsDeferred && !currentMessages[0].IsTracked &&
                                      _pendingMessages.Last == currentMessages[0].PendingNode;

            long fromPosition = currentMessages.Min(message => message.Position);

            for (LinkedListNode<ConsumedApplicationMessage>? node = _pendingMessages.Last;
                 node != null && node.Value.Position >= fromPosition;
                 node = node.Previous)
            {
                // Committed with its sequence already: it's still pending only until acknowledged
                if (node.Value.IsAcknowledging)
                    continue;

                // A message is replayed from its first chunk
                fromPosition = Math.Min(fromPosition, node.Value.Chunks[0].Position);

                SetReplayPendingCore(node.Value);
                node.Value.TaskCompletionSource.TrySetResult(false);
            }

            if (isObservedByReader || IsReadCanceled || IsStopRequested)
                return false;

            // Requested under the lock, so that the reader can't take the messages to be replayed before stopping
            return Interlocked.Increment(ref _restartRequestsCount) == 1;
        }
    }

    /// <summary>
    ///     Gets the number of pending restart requests.
    /// </summary>
    /// <returns>
    ///     The number of pending requests.
    /// </returns>
    public int GetRestartRequestsCount() => _restartRequestsCount;

    /// <summary>
    ///     Marks the specified number of restart requests as handled.
    /// </summary>
    /// <param name="count">
    ///     The number of handled requests.
    /// </param>
    /// <returns>
    ///     <c>true</c> if further requests were added in the meantime, otherwise <c>false</c>.
    /// </returns>
    public bool RemoveRestartRequests(int count)
    {
        // Never below zero: two restarts may handle the same request (e.g. a restart delayed until after a stop and a start, capturing
        // the generation of the restart requested afterwards), which would otherwise disable the restarts requested later on
        int current;
        int updated;

        // Retried only if a rollback added a request concurrently
        do
        {
            current = _restartRequestsCount;
            updated = Math.Max(current - count, 0);
        }
        while (Interlocked.CompareExchange(ref _restartRequestsCount, updated, current) != current);

        return updated > 0;
    }

    /// <summary>
    ///     Discards the pending restart requests, when the restart is overtaken by a stop. The messages to be replayed are kept and
    ///     processed when the reader is started again.
    /// </summary>
    public void ClearRestartRequests()
    {
        // Under the lock, since the rollback checks whether the reading is canceled and requests the restart under the lock: the stop
        // cancels the reading first, so a rollback either sees it canceled or requests the restart before the clear. Otherwise the
        // request would be left behind, with no restart to handle it, and would stop the reader started afterwards.
        lock (_messagesLock)
        {
            Interlocked.Exchange(ref _restartRequestsCount, 0);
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
            _currentMessage = null;
            _replayPendingCount = 0;
        }
    }

    /// <inheritdoc cref="ConsumerChannel{T}.OnReadingEnded" />
    protected override void OnReadingEnded()
    {
        lock (_messagesLock)
        {
            _pendingMessages.Where(message => message.IsBuffered).ForEach(PutBackCore);
        }
    }

    /// <inheritdoc cref="ConsumerChannel{T}.OnReadingInterrupted" />
    /// <remarks>
    ///     The client stays connected if the consumer was stopped in the meantime: the broker doesn't deliver the messages again and nothing
    ///     else replays the ones that weren't rolled back (e.g. because the rollback or a behavior preceding the transaction failed).
    /// </remarks>
    protected override void OnReadingInterrupted()
    {
        lock (_messagesLock)
        {
            _pendingMessages.ForEach(PutBackCore);
        }
    }

    // Like the rollback, never replays a message committed with its sequence, which would be acknowledged twice
    private void PutBackCore(ConsumedApplicationMessage message)
    {
        if (!message.IsAcknowledging && !message.TaskCompletionSource.Task.IsCompleted)
            SetReplayPendingCore(message);
    }

    private bool IsPendingCore(ConsumedApplicationMessage message) => message.PendingNode?.List == _pendingMessages;

    private void SetReplayPendingCore(ConsumedApplicationMessage message)
    {
        if (message.IsReplayPending)
            return;

        message.IsReplayPending = true;
        _replayPendingCount++;
    }

    private void RemoveCore(ConsumedApplicationMessage message)
    {
        if (!IsPendingCore(message))
            return;

        _pendingMessages.Remove(message.PendingNode!);
        message.PendingNode = null;

        if (message.IsReplayPending)
        {
            message.IsReplayPending = false;
            _replayPendingCount--;
        }

        if (_currentMessage == message)
            _currentMessage = null;
    }

    private void ThrowIfRestartPendingCore()
    {
        if (IsRestartPending)
            throw new OperationCanceledException("The reader is being restarted.");
    }

    private bool TryTakeReplayCore([NotNullWhen(true)] out ConsumedApplicationMessage? message)
    {
        if (_replayPendingCount == 0)
        {
            message = null;
            return false;
        }

        // The count matches the pending messages flagged for replay
        message = _pendingMessages.First(pendingMessage => pendingMessage.IsReplayPending);
        _replayPendingCount--;
        message.ResetForReplay();
        _currentMessage = message;
        return true;
    }
}
