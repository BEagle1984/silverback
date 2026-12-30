// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Broker;

namespace Silverback.Messaging.Consuming.KafkaOffsetStore;

/// <summary>
///     An offset to be stored in the <see cref="IKafkaOffsetStore" />.
/// </summary>
/// <param name="Offset">
///     The offset of the last processed message of the partition.
/// </param>
/// <param name="Replace">
///     Whether the offset replaces a greater one, because the partition is being consumed again from a previous position (e.g. after a
///     <see cref="IKafkaConsumer.Seek" />). Otherwise, a greater stored offset must be kept.
/// </param>
public sealed record KafkaOffsetUpdate(KafkaOffset Offset, bool Replace);
