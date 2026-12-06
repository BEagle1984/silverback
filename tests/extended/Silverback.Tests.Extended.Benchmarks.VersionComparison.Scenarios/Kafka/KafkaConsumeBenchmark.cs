// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of consuming a ~200 B JSON message from Kafka, one message at a time (see <see cref="ConsumeBenchmark" />).
/// </summary>
public class KafkaConsumeBenchmark : ConsumeBenchmark
{
    [Params(false, true)]
    public bool TraceBaggage { get; set; }

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Kafka,
        Produce = true,
        Consume = true,
        MessageHandler = _ => Counter.Increment()
    };

    // The baggage is propagated to the message headers, which the consumer restores into its activity
    protected override Activity? StartProduceActivity() => TraceBaggage ? BenchmarkActivity.StartWithBaggage() : null;
}
