// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The reasons why a partition is paused.
/// </summary>
[Flags]
internal enum PauseReasons
{
    /// <summary>
    ///     The partition isn't paused.
    /// </summary>
    None = 0,

    /// <summary>
    ///     The partition was paused by the user.
    /// </summary>
    User = 1,

    /// <summary>
    ///     The channel is being restarted (e.g. after a rollback or a seek): the records fetched in the meantime couldn't be taken by any
    ///     channel.
    /// </summary>
    Restart = 2,

    /// <summary>
    ///     The end of the partition was reached while catching up to disconnect (see <see cref="Configuration.Kafka.CatchUpMode.Disconnect" />).
    /// </summary>
    End = 4
}
