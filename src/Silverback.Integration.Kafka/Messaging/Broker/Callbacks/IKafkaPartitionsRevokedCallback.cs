// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnPartitionsRevoked" /> callback.
/// </summary>
public interface IKafkaPartitionsRevokedCallback : IKafkaConsumerCallback
{
    /// <summary>
    ///     Called immediately prior to a group partition assignment being revoked, or when it was lost (e.g. after a session timeout).
    /// </summary>
    /// <remarks>
    ///     No message of the revoked partitions is being processed anymore. When the partitions are lost, their messages might still be being
    ///     processed instead, and their offsets aren't committed. The context doesn't tell the two cases apart.
    /// </remarks>
    /// <param name="context">
    ///     The context of the callback.
    /// </param>
    void OnPartitionsRevoked(KafkaPartitionsRevokedCallbackContext context);
}
