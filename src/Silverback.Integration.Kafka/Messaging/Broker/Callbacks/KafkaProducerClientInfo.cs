// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Configuration.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Describes the Kafka producer client that raised an event. The client can be shared by several <see cref="IProducer" />, one for each
///     endpoint, and a transactional producer uses a client for each transactional id.
/// </summary>
/// <param name="Name">
///     The client name.
/// </param>
/// <param name="Configuration">
///     The client configuration.
/// </param>
public sealed record KafkaProducerClientInfo(string Name, KafkaProducerConfiguration Configuration)
{
    /// <summary>
    ///     Gets the transactional id, or <c>null</c> if the producer isn't transactional.
    /// </summary>
    public string? TransactionalId => Configuration.TransactionalId;
}
