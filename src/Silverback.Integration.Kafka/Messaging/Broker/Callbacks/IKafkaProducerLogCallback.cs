// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnProducerLog" /> callback.
/// </summary>
public interface IKafkaProducerLogCallback : IKafkaProducerCallback
{
    /// <summary>
    ///     Called when a log message is being reported by the underlying producer.
    /// </summary>
    /// <param name="context">
    ///     The context of the callback. Set <see cref="KafkaProducerLogCallbackContext.Handled" /> to prevent the message from being
    ///     logged.
    /// </param>
    void OnProducerLog(KafkaProducerLogCallbackContext context);
}
