// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnPartitionsAssigned" /> callback.
/// </summary>
public interface IKafkaPartitionsAssignedCallback : IKafkaConsumerCallback
{
    /// <summary>
    ///     Called when a new consumer group partition assignment has been received by the consumer.
    /// </summary>
    /// <remarks>
    ///     If the consumer lost the partitions before (e.g. after a session timeout), the messages received until then might still be being
    ///     processed. An offset that the subscribers save by themselves can then still change after this callback reads it.
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback. Set <see cref="KafkaPartitionsAssignedCallbackContext.Offsets" /> to choose the start offsets.
    /// </param>
    void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context);
}
