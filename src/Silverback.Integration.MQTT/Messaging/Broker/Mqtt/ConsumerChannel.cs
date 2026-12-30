// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Silverback.Diagnostics;

namespace Silverback.Messaging.Broker.Mqtt;

/// <summary>
///     The channel buffering the messages to be processed by one reader at a time. Unlike Kafka, MQTT can't seek: the channel outlives its
///     incarnations, and each one replays the messages that weren't resolved yet from memory, before reading any other message.
/// </summary>
/// <remarks>
///     The incarnations are started and ended by the <see cref="ConsumerChannelsManager" />, whose lock also guards the messages to be
///     replayed: the methods with the <c>Core</c> suffix, and <see cref="Reset" />, require it to be held.
/// </remarks>
internal class ConsumerChannel : ConsumerChannel<ConsumedApplicationMessage>
{
    // The messages that the current incarnation must replay, in the order they were received
    private readonly Queue<ConsumedApplicationMessage> _replayQueue = [];

    public ConsumerChannel(int capacity, int index, ISilverbackLogger logger)
        : base(capacity, index.ToString(CultureInfo.InvariantCulture), logger)
    {
    }

    /// <summary>
    ///     Schedules the messages to be replayed by the incarnation about to be started.
    /// </summary>
    /// <param name="messages">
    ///     All the messages of the channel that were read and not resolved yet, in the order they were received.
    /// </param>
    public void PrepareReplayCore(IEnumerable<ConsumedApplicationMessage> messages)
    {
        _replayQueue.Clear();

        foreach (ConsumedApplicationMessage message in messages)
        {
            message.IsReplayPending = true;
            _replayQueue.Enqueue(message);
        }
    }

    /// <summary>
    ///     Takes the oldest message to be replayed, if any. From now on it can be resolved.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <returns>
    ///     <c>true</c> if there was a message to be replayed, otherwise <c>false</c>.
    /// </returns>
    public bool TryTakeReplayedCore([NotNullWhen(true)] out ConsumedApplicationMessage? message)
    {
        if (!_replayQueue.TryDequeue(out message))
            return false;

        message.IsReplayPending = false;
        return true;
    }

    /// <summary>
    ///     Throws an <see cref="OperationCanceledException" /> if the reading is stopping, for no other message to be processed.
    /// </summary>
    public void ThrowIfStopping()
    {
        if (IsReadingStopping)
            throw new OperationCanceledException("The reading is stopping.", ReadCancellationToken);
    }

    /// <inheritdoc cref="ConsumerChannel{T}.Reset" />
    public override void Reset()
    {
        base.Reset();

        // The messages belong to the session that ended, and the broker delivers them again
        _replayQueue.Clear();
    }
}
