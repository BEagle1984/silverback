// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Represents a channel used to consume the messages from a topic (or partition).
/// </summary>
internal interface IConsumerChannel
{
    /// <summary>
    ///     Gets the unique identifier of the channel. Used to identify the channel in the logs.
    /// </summary>
    string Id { get; }

    /// <summary>
    ///     Gets the <see cref="CancellationToken" /> that is canceled when the reading stops.
    /// </summary>
    CancellationToken ReadCancellationToken { get; }

    /// <summary>
    ///     Gets the current or last incarnation of the channel, or <c>null</c> if the reading was never started.
    /// </summary>
    ChannelIncarnation? Incarnation { get; }

    /// <summary>
    ///     Prepares the channel to be read by the specified incarnation. The previous one, if any, must be dead already.
    /// </summary>
    /// <param name="incarnation">
    ///     The new incarnation.
    /// </param>
    void StartReading(ChannelIncarnation incarnation);

    /// <summary>
    ///     Aborts the pending sequences and the incomplete chunked messages, which are consumed again. Called when the reader exited.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task AbortPendingAsync();
}
