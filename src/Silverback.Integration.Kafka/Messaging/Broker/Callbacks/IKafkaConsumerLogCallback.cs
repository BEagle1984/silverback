// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnConsumerLog" /> callback.
/// </summary>
public interface IKafkaConsumerLogCallback : IKafkaConsumerCallback
{
    /// <summary>
    ///     Called when a log message is being reported by the underlying consumer.
    /// </summary>
    /// <param name="context">
    ///     The context of the callback. Set <see cref="KafkaConsumerLogCallbackContext.Handled" /> to prevent the message from being
    ///     logged.
    /// </param>
    void OnConsumerLog(KafkaConsumerLogCallbackContext context);
}
