// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of consuming a ~200 B JSON message from the mocked Kafka broker, in batches of 100 messages streamed to the
///     subscriber as an <c>IAsyncEnumerable</c> (see <see cref="ConsumeBenchmark" />).
/// </summary>
public class MockedKafkaConsumeBatchBenchmark : ConsumeBenchmark
{
    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = MockedBroker.Kafka,
        Produce = true,
        Consume = true,
        ConsumeBatchSize = 100,
        StreamHandler = CountAsync
    };
}
