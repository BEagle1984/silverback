// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Broker.Callbacks.Statistics;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaProducerStatisticsCallback" />.
/// </summary>
/// <param name="Statistics">
///     The deserialized statistics, or <c>null</c> if they couldn't be deserialized.
/// </param>
/// <param name="RawStatistics">
///     The raw statistics string.
/// </param>
/// <param name="Client">
///     The related producer client.
/// </param>
public sealed record KafkaProducerStatisticsCallbackContext(KafkaStatistics? Statistics, string RawStatistics, KafkaProducerClientInfo Client);
