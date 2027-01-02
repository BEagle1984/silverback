// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaProducerLogCallback" />.
/// </summary>
/// <param name="LogMessage">
///     The log message.
/// </param>
/// <param name="Client">
///     The related producer client.
/// </param>
public sealed record KafkaProducerLogCallbackContext(LogMessage LogMessage, KafkaProducerClientInfo Client)
{
    /// <summary>
    ///     Gets or sets a value indicating whether the log message was handled/written. When <c>true</c> the message will not be logged by
    ///     Silverback. It's initially <c>false</c> and a callback sees the value set by the ones invoked before it.
    /// </summary>
    public bool Handled { get; set; }
}
