// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     Describes how Silverback is configured for a scenario (see <see cref="ISilverbackVersion.AddSilverback" />).
/// </summary>
/// <remarks>
///     The broker endpoints produce and consume the <see cref="SampleMessage" /> on a single topic (a single partition with Kafka). With
///     MQTT, the producer and the consumer are separate clients and both use QoS 1.
/// </remarks>
public sealed class ScenarioSettings
{
    /// <summary>
    ///     The batch size of the outbox worker, set explicitly so that it's the same in all the compared versions, whatever their default.
    ///     The outbox scenario stores its messages in chunks of this size.
    /// </summary>
    public const int OutboxBatchSize = 1000;

    /// <summary>
    ///     Gets the types of the subscribers to be registered as singletons, in order. The types must be distinct, since Silverback invokes
    ///     a type only once, even if it's registered more than once.
    /// </summary>
    public IReadOnlyList<Type> SingletonSubscribers { get; init; } = [];

    /// <summary>
    ///     Gets the number of behaviors that only call the next handler, to be added to the bus pipeline.
    /// </summary>
    public int PassThroughBehaviorsCount { get; init; }

    /// <summary>
    ///     Gets the handler of the consumed messages, to be registered as a delegate subscriber.
    /// </summary>
    public Action<SampleMessage>? MessageHandler { get; init; }

    /// <summary>
    ///     Gets the handler of the consumed batches or streams, to be registered as a delegate subscriber.
    /// </summary>
    public Func<IAsyncEnumerable<SampleMessage>, Task>? StreamHandler { get; init; }

    /// <summary>
    ///     Gets the broker to connect to.
    /// </summary>
    public BrokerType Broker { get; init; }

    /// <summary>
    ///     Gets the endpoint of the real broker to connect to, or <c>null</c> to connect to the mocked one.
    /// </summary>
    public DnsEndPoint? RealBrokerEndpoint { get; private set; }

    /// <summary>
    ///     Gets the name of the topic, also used to name the Kafka consumer group and the MQTT clients. With a real broker, it's unique
    ///     for each host, so that no state is shared across the iterations.
    /// </summary>
    public string Topic { get; private set; } = "benchmark";

    /// <summary>
    ///     Gets a value indicating whether a producer endpoint is configured.
    /// </summary>
    public bool Produce { get; init; }

    /// <summary>
    ///     Gets a value indicating whether the producer endpoint stores the messages in the in-memory outbox, which an outbox worker
    ///     produces in batches of <see cref="OutboxBatchSize" /> messages.
    /// </summary>
    public bool StoreToOutbox { get; init; }

    /// <summary>
    ///     Gets a value indicating whether a consumer endpoint is configured.
    /// </summary>
    public bool Consume { get; init; }

    /// <summary>
    ///     Gets the size of the batches the consumed messages are processed in, or <c>null</c> to process them one by one.
    /// </summary>
    public int? ConsumeBatchSize { get; init; }

    /// <summary>
    ///     Gets a value indicating whether the consumed messages are streamed to the <see cref="StreamHandler" /> as an unbounded stream
    ///     (instead of being processed one by one or in batches).
    /// </summary>
    public bool AllowStreaming { get; init; }

    /// <summary>
    ///     Connects to the real broker (see <see cref="RealBrokersEnvironment" />), with a topic of its own.
    /// </summary>
    internal void UseRealBroker()
    {
        RealBrokerEndpoint = RealBrokersEnvironment.GetEndpoint(Broker);
        Topic = $"benchmark-{Guid.NewGuid():N}";
    }
}
