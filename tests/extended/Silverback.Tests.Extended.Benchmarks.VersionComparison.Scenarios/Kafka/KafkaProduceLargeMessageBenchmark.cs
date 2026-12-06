// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of publishing a ~64 KB JSON message to Kafka, awaiting each message in turn, where the copies of the message
///     weigh more than the per-message overhead.
/// </summary>
/// <remarks>
///     Fewer messages are produced per iteration than in the other scenarios, since the mocked topic retains them until the host is
///     disposed.
/// </remarks>
public class KafkaProduceLargeMessageBenchmark : HostBenchmark
{
    private const int OperationsCount = 1000;

    private static readonly SampleMessage Message = SampleMessage.Create(64 * 1024);

    [Benchmark(Description = "Produce 64 KB", OperationsPerInvoke = OperationsCount)]
    public async Task PublishAsync()
    {
        for (int i = 0; i < OperationsCount; i++)
        {
            await Api.PublishAsync(Message);
        }
    }

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Kafka,
        Produce = true
    };

    protected override void OnHostStarted() => WarmUpProducer(Message);
}
