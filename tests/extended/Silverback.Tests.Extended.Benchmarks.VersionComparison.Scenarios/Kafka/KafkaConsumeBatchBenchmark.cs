// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of consuming a ~200 B JSON message from Kafka, in batches of 100 messages streamed to the
///     subscriber as an <c>IAsyncEnumerable</c> (see <see cref="ConsumeBenchmark" />).
/// </summary>
public class KafkaConsumeBatchBenchmark : ConsumeBenchmark
{
    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Kafka,
        Produce = true,
        Consume = true,
        ConsumeBatchSize = 100,
        StreamHandler = CountAsync
    };
}
