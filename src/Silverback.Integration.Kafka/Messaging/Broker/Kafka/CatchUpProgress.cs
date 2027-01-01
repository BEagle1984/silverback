// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Whether a partition is consumed up to its end.
/// </summary>
internal enum CatchUpProgress
{
    /// <summary>
    ///     The end wasn't reached yet, or some records before it are still to be processed.
    /// </summary>
    Pending,

    /// <summary>
    ///     The only unresolved records before the end are waiting for other ones (e.g. the chunks of an incomplete message).
    /// </summary>
    Waiting,

    /// <summary>
    ///     Every record before the end is resolved.
    /// </summary>
    Completed
}
