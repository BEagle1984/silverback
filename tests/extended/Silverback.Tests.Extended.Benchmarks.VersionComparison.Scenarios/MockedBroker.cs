// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     The mocked broker a scenario connects to.
/// </summary>
public enum MockedBroker
{
    /// <summary>
    ///     No broker: the scenario only uses the message bus.
    /// </summary>
    None,

    /// <summary>
    ///     The mocked Kafka of <c>Silverback.Integration.Kafka.Testing</c>.
    /// </summary>
    Kafka,

    /// <summary>
    ///     The mocked MQTT broker of <c>Silverback.Integration.MQTT.Testing</c>.
    /// </summary>
    Mqtt
}
