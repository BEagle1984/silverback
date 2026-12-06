// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     The broker a scenario connects to: the mock of the testing package, or a real broker in a Docker container when the scenarios are
///     run with <c>--real-brokers</c>.
/// </summary>
public enum BrokerType
{
    /// <summary>
    ///     No broker: the scenario only uses the message bus.
    /// </summary>
    None,

    /// <summary>
    ///     Kafka: the mock of <c>Silverback.Integration.Kafka.Testing</c>, or a single-node Kafka broker.
    /// </summary>
    Kafka,

    /// <summary>
    ///     MQTT: the mock of <c>Silverback.Integration.MQTT.Testing</c>, or a single-node EMQX broker.
    /// </summary>
    Mqtt
}
