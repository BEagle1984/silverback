// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Stops the consumer when the application is shutting down.
/// </summary>
internal interface IConsumerShutdownHandler
{
    /// <summary>
    ///     Stops the consumer and waits for the messages being processed, unless it's already stopped: a subscriber might then be waiting for
    ///     another client (e.g. publishing while the broker is unavailable), which is disconnected only after all consumers are stopped. The
    ///     disconnection of the consumer's own client waits for the processing in any case.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask StopForShutdownAsync();
}
