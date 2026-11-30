// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Producing.EndpointResolvers;

/// <summary>
///     Exposes the topic of a dynamic resolver that resolves only the partition per message, e.g. for the testing helper.
/// </summary>
internal interface IKafkaFixedTopicProducerEndpointResolver
{
    /// <summary>
    ///     Gets the topic, or <c>null</c> if it is resolved per message as well.
    /// </summary>
    string? FixedTopic { get; }
}
