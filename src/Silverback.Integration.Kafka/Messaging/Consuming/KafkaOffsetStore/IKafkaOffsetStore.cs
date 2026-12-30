// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Threading.Tasks;
using Silverback.Messaging.Broker;

namespace Silverback.Messaging.Consuming.KafkaOffsetStore;

/// <summary>
///     The client side offset store.
/// </summary>
public interface IKafkaOffsetStore
{
    /// <summary>
    ///     Returns the stored offsets for the specified consumer group.
    /// </summary>
    /// <param name="groupId">
    ///     The consumer group id.
    /// </param>
    /// <returns>
    ///     The collection of <see cref="KafkaOffset" /> that have been stored.
    /// </returns>
    IReadOnlyCollection<KafkaOffset> GetStoredOffsets(string groupId);

    /// <summary>
    ///     Stores the specified offsets.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An offset that isn't greater than the stored one must be ignored, unless <see cref="KafkaOffsetUpdate.Replace" /> is set:
    ///         the comparison and the update must be a single operation, since the method can be called concurrently for the same partition.
    ///         Storing the same offset again must succeed.
    ///     </para>
    ///     <para>
    ///         Either all the offsets are stored or none of them. If the context has an enlisted storage transaction, the offsets must be
    ///         stored in it, and the transaction must be rolled back if the method fails.
    ///     </para>
    /// </remarks>
    /// <param name="groupId">
    ///     The consumer group id.
    /// </param>
    /// <param name="offsets">
    ///     The offsets.
    /// </param>
    /// <param name="context">
    ///     The <see cref="ISilverbackContext" />, whose enlisted storage transaction (if any) must be used, or <c>null</c> to store the
    ///     offsets outside any enlisted transaction.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task StoreOffsetsAsync(string groupId, IReadOnlyCollection<KafkaOffsetUpdate> offsets, ISilverbackContext? context = null);
}
