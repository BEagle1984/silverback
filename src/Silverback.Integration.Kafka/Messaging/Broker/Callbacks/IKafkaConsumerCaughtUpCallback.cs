// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Configuration.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnConsumerCaughtUpAsync" /> callback.
/// </summary>
/// <remarks>
///     The <see cref="KafkaConsumerConfiguration.CatchUpMode" /> must be set, otherwise the consumer doesn't track whether it's
///     caught up.
/// </remarks>
public interface IKafkaConsumerCaughtUpCallback : IKafkaConsumerCallback
{
    /// <summary>
    ///     Called when the consumer is caught up, meaning that every partition assigned to it reached its end and all its messages are
    ///     processed (see <see cref="CatchUpMode" />).
    /// </summary>
    /// <remarks>
    ///     The callback is invoked once per connection: a reconnect starts a new catch-up. In <see cref="CatchUpMode.Disconnect" />
    ///     mode, the consumer is disconnected after the callback returns.
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnConsumerCaughtUpAsync(KafkaConsumerCaughtUpCallbackContext context);
}
