// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IKafkaPartitionsAssignedCallback" />.
/// </summary>
/// <param name="Partitions">
///     The assigned partitions.
/// </param>
/// <param name="Consumer">
///     The related consumer.
/// </param>
public sealed record KafkaPartitionsAssignedCallbackContext(IReadOnlyCollection<TopicPartition> Partitions, IKafkaConsumer Consumer)
{
    /// <summary>
    ///     Gets or sets the actual partitions to consume from and their start offsets. Initially they are the assigned partitions, with the
    ///     offset set to <see cref="Offset.Unset" />, and a callback sees the value set by the ones invoked before it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The offset may be a specific offset, or a special value (<c>Beginning</c>, <c>End</c> or <c>Unset</c>). If <c>Unset</c>,
    ///         consumption will resume from the last committed offset for each partition, or if there is no committed offset, in accordance
    ///         with the <c>auto.offset.reset</c> configuration property.
    ///     </para>
    ///     <para>
    ///         The partitions are not required to match the assignment provided by the consumer group, but typically will, and must not
    ///         contain duplicates. They must match it when the partitions are assigned cooperatively, that is with the
    ///         <see cref="PartitionAssignmentStrategy.CooperativeSticky" /> strategy or the <see cref="GroupProtocol.Consumer" /> group
    ///         protocol: only the offsets can be changed, and setting other partitions is handled as a failure of the callback.
    ///     </para>
    /// </remarks>
    public IReadOnlyCollection<TopicPartitionOffset> Offsets
    {
        get;

        // Copied, since the collection is read once the scope of the callback is disposed
        set => field = [.. Check.NotNull(value)];
    } = [.. Partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset))];
}
