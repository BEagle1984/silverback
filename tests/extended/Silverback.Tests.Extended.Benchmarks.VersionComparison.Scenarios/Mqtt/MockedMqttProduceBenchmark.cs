// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Mqtt;

/// <summary>
///     Measures the cost of publishing a ~200 B JSON message with QoS 1 to the mocked MQTT broker, which stands in for the MQTTnet
///     client. The measurement includes the mocked client, whose cost can change between the versions (see the README methodology).
/// </summary>
public class MockedMqttProduceBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    private static readonly SampleMessage Message = SampleMessage.Create();

    [Benchmark(Description = "Produce", OperationsPerInvoke = OperationsCount)]
    public async Task PublishAsync()
    {
        for (int i = 0; i < OperationsCount; i++)
        {
            await Api.PublishAsync(Message);
        }
    }

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = MockedBroker.Mqtt,
        Produce = true
    };
}
