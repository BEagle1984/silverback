// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaConsumerLogCallback" />.
/// </summary>
/// <param name="LogMessage">
///     The log message.
/// </param>
/// <param name="Consumer">
///     The related consumer.
/// </param>
public sealed record KafkaConsumerLogCallbackContext(LogMessage LogMessage, IKafkaConsumer Consumer)
{
    /// <summary>
    ///     Gets or sets a value indicating whether the log message was handled/written. When <c>true</c> the message will not be logged by
    ///     Silverback. It's initially <c>false</c> and a callback sees the value set by the ones invoked before it.
    /// </summary>
    /// <remarks>
    ///     Silverback handles the log message of an exceeded <c>MaxPollIntervalMs</c> before invoking the callbacks registered by the
    ///     application, whatever they set.
    /// </remarks>
    public bool Handled { get; set; }
}
