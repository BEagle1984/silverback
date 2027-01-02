// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnProducerStatistics" /> callback.
/// </summary>
public interface IKafkaProducerStatisticsCallback : IKafkaProducerCallback
{
    /// <summary>
    ///     Called on statistics events.
    /// </summary>
    /// <remarks>
    ///     You can enable statistics and set the statistics interval using the <c>StatisticsIntervalMs</c>
    ///     configuration property (disabled by default).
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    void OnProducerStatistics(KafkaProducerStatisticsCallbackContext context);
}
