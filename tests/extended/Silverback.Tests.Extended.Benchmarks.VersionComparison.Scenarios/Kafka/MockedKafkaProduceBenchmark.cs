// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of publishing a ~200 B JSON message to the mocked Kafka broker, which stands in for the Confluent client. The
///     measurement includes the mocked producer, whose cost can change between the versions (see the README methodology).
/// </summary>
public class MockedKafkaProduceBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    private static readonly SampleMessage Message = SampleMessage.Create();

    [Params(false, true)]
    public bool TraceBaggage { get; set; }

    [Benchmark(Description = "Produce", OperationsPerInvoke = OperationsCount)]
    public async Task PublishAsync()
    {
        // The activity is started in the benchmark, since the current activity doesn't reliably flow from the setup
        using Activity? activity = TraceBaggage ? BenchmarkActivity.StartWithBaggage() : null;

        for (int i = 0; i < OperationsCount; i++)
        {
            await Api.PublishAsync(Message);
        }
    }

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = MockedBroker.Kafka,
        Produce = true
    };
}
