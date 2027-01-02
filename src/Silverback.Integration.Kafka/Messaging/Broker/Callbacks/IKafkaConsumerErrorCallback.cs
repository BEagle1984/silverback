// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnConsumerError" /> callback.
/// </summary>
public interface IKafkaConsumerErrorCallback : IKafkaConsumerCallback
{
    /// <summary>
    ///     Called when an error is reported by the underlying consumer.
    /// </summary>
    /// <remarks>
    ///     Note that the system (either the Kafka client itself or Silverback) will try to automatically
    ///     recover from all errors automatically, so these errors have to be considered mostly informational.
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback. Set <see cref="KafkaConsumerErrorCallbackContext.Handled" /> to prevent the error from being
    ///     logged.
    /// </param>
    void OnConsumerError(KafkaConsumerErrorCallbackContext context);
}
