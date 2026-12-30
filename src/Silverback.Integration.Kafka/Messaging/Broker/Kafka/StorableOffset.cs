// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     An offset that can be stored in the client side offset store.
/// </summary>
/// <param name="Offset">
///     The offset of the last processed message of the partition.
/// </param>
/// <param name="Replacement">
///     The replacement to be completed once the offset is stored, or <c>null</c> if the offset doesn't replace a greater one.
/// </param>
internal readonly record struct StorableOffset(KafkaOffset Offset, OffsetReplacement? Replacement);
