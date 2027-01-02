// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaConsumerCaughtUpCallback" />.
/// </summary>
/// <param name="Consumer">
///     The related consumer.
/// </param>
public sealed record KafkaConsumerCaughtUpCallbackContext(IKafkaConsumer Consumer);
