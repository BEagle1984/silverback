// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnConsumerStatistics" /> callback.
/// </summary>
public interface IKafkaConsumerStatisticsCallback : IKafkaConsumerCallback
{
    /// <summary>
    ///     Called on statistics events.
    /// </summary>
    /// <remarks>
    ///     You can enable statistics and set the statistics interval using the <c>StatisticsIntervalMs</c>
    ///     configuration property (disabled by default).
    ///     <para>
    ///         The callback must not wait for the client to connect, disconnect or reconnect, nor for the consumer to start or stop, since the
    ///         consumer waits for the callback: start the call without waiting for it.
    ///     </para>
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    void OnConsumerStatistics(KafkaConsumerStatisticsCallbackContext context);
}
