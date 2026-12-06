// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of publishing a ~200 B JSON message to Kafka, awaiting each message in turn. The measurement includes the mocked
///     producer, whose cost can change between the versions (see the README methodology), or the Confluent client and the round trip to
///     the real broker, with the client's default settings (e.g. the time it lingers before sending).
/// </summary>
/// <remarks>
///     Against a real broker, each message takes about 5 ms, mostly the time the client lingers before sending (<c>linger.ms</c>), so
///     fewer messages are produced per iteration, and the baggage is left out, since its cost is a few microseconds.
/// </remarks>
public class KafkaProduceBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    private const int RealBrokerOperationsCount = 1000;

    private static readonly SampleMessage Message = SampleMessage.Create();

    public static IEnumerable<bool> TraceBaggageValues => VersionComparisonRunner.UseRealBrokers ? [false] : [false, true];

    [ParamsSource(nameof(TraceBaggageValues))]
    public bool TraceBaggage { get; set; }

    [Benchmark(Description = "Produce", OperationsPerInvoke = OperationsCount)]
    [BenchmarkCategory(VersionComparisonRunner.MockedBrokersCategory)]
    public Task PublishAsync() => PublishCoreAsync(OperationsCount);

    [Benchmark(Description = "Produce", OperationsPerInvoke = RealBrokerOperationsCount)]
    [BenchmarkCategory(VersionComparisonRunner.RealBrokersCategory)]
    public Task PublishToRealBrokerAsync() => PublishCoreAsync(RealBrokerOperationsCount);

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Kafka,
        Produce = true
    };

    protected override void OnHostStarted() => WarmUpProducer(Message);

    private async Task PublishCoreAsync(int count)
    {
        // The activity is started in the benchmark, since the current activity doesn't reliably flow from the setup
        using Activity? activity = TraceBaggage ? BenchmarkActivity.StartWithBaggage() : null;

        for (int i = 0; i < count; i++)
        {
            await Api.PublishAsync(Message);
        }
    }
}
