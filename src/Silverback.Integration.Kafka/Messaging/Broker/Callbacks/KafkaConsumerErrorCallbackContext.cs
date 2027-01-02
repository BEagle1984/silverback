// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaConsumerErrorCallback" />.
/// </summary>
/// <param name="Error">
///     The error details.
/// </param>
/// <param name="Consumer">
///     The related consumer.
/// </param>
public sealed record KafkaConsumerErrorCallbackContext(Error Error, IKafkaConsumer Consumer)
{
    /// <summary>
    ///     Gets or sets a value indicating whether the error was handled. When <c>true</c> the error will not be logged by Silverback.
    ///     It's initially <c>false</c> and a callback sees the value set by the ones invoked before it.
    /// </summary>
    public bool Handled { get; set; }
}
