// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaOffsetCommittedCallback" />.
/// </summary>
/// <param name="CommittedOffsets">
///     The per-partition offsets and success or error information and the overall operation success or error information.
/// </param>
/// <param name="Consumer">
///     The related consumer.
/// </param>
public sealed record KafkaOffsetCommittedCallbackContext(CommittedOffsets CommittedOffsets, IKafkaConsumer Consumer);
