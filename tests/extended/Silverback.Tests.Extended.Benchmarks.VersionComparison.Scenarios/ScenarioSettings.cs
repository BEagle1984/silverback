// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     Describes how Silverback is configured for a scenario (see <see cref="ISilverbackVersion.AddSilverback" />).
/// </summary>
/// <remarks>
///     The broker endpoints produce and consume the <see cref="SampleMessage" /> on a single topic (a single partition with Kafka). With
///     MQTT, the producer and the consumer are separate clients and both use QoS 1, and the consumer requests a persistent session.
/// </remarks>
public sealed class ScenarioSettings
{
    /// <summary>
    ///     Gets the interval between the rounds of the outbox worker, short enough not to dominate the time measured when draining the
    ///     outbox.
    /// </summary>
    public static TimeSpan OutboxWorkerInterval { get; } = TimeSpan.FromMilliseconds(10);

    /// <summary>
    ///     Gets the maximum number of messages the outbox worker produces per round, larger than the messages stored per iteration: the
    ///     worker awaits the delivery reports at the end of each round, which some mocked producers delay (e.g. by 10 ms in 5.10.0), so
    ///     smaller rounds would multiply this delay.
    /// </summary>
    public static int OutboxWorkerBatchSize { get; } = 100_000;

    /// <summary>
    ///     Gets the types of the subscribers to be registered as singletons, in order. Silverback subscribes each type only once, ignoring
    ///     the duplicates.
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
    ///     Gets the mocked broker to connect to.
    /// </summary>
    public MockedBroker Broker { get; init; }

    /// <summary>
    ///     Gets a value indicating whether a producer endpoint is configured.
    /// </summary>
    public bool Produce { get; init; }

    /// <summary>
    ///     Gets a value indicating whether the producer endpoint stores the messages in the in-memory outbox, which an outbox worker
    ///     polling every <see cref="OutboxWorkerInterval" /> produces.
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
}
