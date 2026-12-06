// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of consuming a ~200 B JSON message from Kafka, as an unbounded stream, an <c>IAsyncEnumerable</c> of all the
///     messages of the partition (see <see cref="ConsumeBenchmark" />).
/// </summary>
public class KafkaConsumeStreamBenchmark : ConsumeBenchmark
{
    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Kafka,
        Produce = true,
        Consume = true,
        AllowStreaming = true,
        StreamHandler = CountAsync
    };
}
