// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Mqtt;

/// <summary>
///     Measures the cost of consuming a ~200 B JSON message from the MQTT broker with QoS 1 (see <see cref="ConsumeBenchmark" />).
///     The consumer client stays connected while the messages are produced: the real broker sends it right away the messages that fit
///     its in-flight window, which wait for the consumer to start, and queues the others until the previous ones are acknowledged.
/// </summary>
public class MqttConsumeBenchmark : ConsumeBenchmark
{
    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Mqtt,
        Produce = true,
        Consume = true,
        MessageHandler = _ => Counter.Increment()
    };
}
