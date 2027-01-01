// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     What the <see cref="KafkaConsumer" /> must do with a polled result, in the order of the values.
/// </summary>
[Flags]
internal enum PolledResultActions
{
    /// <summary>
    ///     Nothing: the result is dropped, or stays held.
    /// </summary>
    None = 0,

    /// <summary>
    ///     Seek the client again to the <see cref="PartitionState.RestartOffset" />.
    /// </summary>
    Seek = 1,

    /// <summary>
    ///     Track the record or the end of the partition. The record isn't taken if the client must return it again.
    /// </summary>
    Track = 2,

    /// <summary>
    ///     Pause the partition until the next channel starts.
    /// </summary>
    Pause = 4,

    /// <summary>
    ///     Write the result to the channel.
    /// </summary>
    Take = 8
}
