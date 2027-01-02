// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Configuration.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnEndOfTopicPartitionReachedAsync" /> callback.
/// </summary>
/// <remarks>
///     The <see cref="KafkaConsumerConfiguration.EnablePartitionEof" /> must be set to <c>true</c> in the
///     <see cref="KafkaConsumerConfiguration" /> (or the <see cref="KafkaConsumerConfiguration.CatchUpMode" /> must be set), otherwise
///     the underlying library will not emit this event.
/// </remarks>
public interface IKafkaPartitionEofCallback : IKafkaConsumerCallback
{
    /// <summary>
    ///     Called to report that the end of a partition has been reached, meaning that it has been completely
    ///     consumed.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The <see cref="KafkaConsumerConfiguration.EnablePartitionEof" /> must be set to <c>true</c> in the
    ///         <see cref="KafkaConsumerConfiguration" /> (or the <see cref="KafkaConsumerConfiguration.CatchUpMode" /> must be set),
    ///         otherwise the underlying library will not emit this event.
    ///     </para>
    ///     <para>
    ///         It can be called again for the same end, for example after the partition is sought, or paused and resumed. If the partitions
    ///         are processed together, a retry or a seek of one of them can cause it for the others too.
    ///     </para>
    ///     <para>
    ///         In <see cref="CatchUpMode.Disconnect" /> mode it might not be called for every partition, since the consumer can be
    ///         disconnected before (see <see cref="IKafkaConsumerCaughtUpCallback" />).
    ///     </para>
    ///     <para>
    ///         The callback must not wait until the consumer is caught up (see <see cref="IKafkaConsumer.WaitUntilCaughtUpAsync" />),
    ///         nor wait for the client to connect, disconnect or reconnect, or for the consumer to start or stop, because the consumer waits
    ///         for the callback to return: start the call without waiting for it.
    ///     </para>
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnEndOfTopicPartitionReachedAsync(KafkaPartitionEofCallbackContext context);
}
