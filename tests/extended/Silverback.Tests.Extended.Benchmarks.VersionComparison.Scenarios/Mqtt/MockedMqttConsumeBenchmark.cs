// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Mqtt;

/// <summary>
///     Measures the cost of consuming a ~200 B JSON message from the mocked MQTT broker with QoS 1 (see <see cref="ConsumeBenchmark" />).
///     The messages are produced while the consumer client is disconnected, and its persistent session retains them: the measurement
///     includes reconnecting the client.
/// </summary>
public class MockedMqttConsumeBenchmark : ConsumeBenchmark
{
    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = MockedBroker.Mqtt,
        Produce = true,
        Consume = true,
        MessageHandler = _ => Counter.Increment()
    };
}
