// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The outcome of tracking a polled record.
/// </summary>
internal enum PolledRecordOutcome
{
    /// <summary>
    ///     The record is tracked.
    /// </summary>
    Tracked,

    /// <summary>
    ///     The record is tracked, and is the first one of a partition whose offsets went back.
    /// </summary>
    StartedOver,

    /// <summary>
    ///     The offsets went back, while previous records can still be being processed: the position must be moved to the record.
    /// </summary>
    WentBack,

    /// <summary>
    ///     The record follows the end that the partition must be paused at: the client must be sought back to it.
    /// </summary>
    PastEnd
}
