// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     What a <see cref="PartitionState" /> must know about the consumer to handle a polled result.
/// </summary>
/// <param name="HoldNumber">
///     The <see cref="PartitionState.HoldNumber" />, if the result is held.
/// </param>
/// <param name="IsFirstAttempt">
///     Whether the result was just polled, instead of being refused by a channel that began to end.
/// </param>
/// <param name="IsStarted">
///     Whether the consumer is started and not stopping.
/// </param>
/// <param name="IsChannelLive">
///     Whether the channel of the partition is registered and not ending.
/// </param>
/// <param name="ClientPosition">
///     The position of the client, if needed (see <see cref="PartitionState.NeedsClientPosition" />).
/// </param>
internal readonly record struct PollContext(
    long HoldNumber,
    bool IsFirstAttempt,
    bool IsStarted,
    bool IsChannelLive,
    Offset? ClientPosition = null);
