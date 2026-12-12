// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of publishing a ~200 B JSON message to the in-memory outbox and producing it to Kafka via the
///     outbox worker: the benchmark stores a chunk of messages, runs the worker until the outbox is empty, and repeats.
/// </summary>
/// <remarks>
///     The scheduled processing of the worker is paused, so that only the benchmark runs it, and the chunks match the batch size of the
///     worker, since the cost of removing a message from the in-memory outbox grows with the number of stored messages (see the README
///     methodology).
/// </remarks>
public class KafkaOutboxBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    private const int ChunkSize = ScenarioSettings.OutboxBatchSize;

    private static readonly SampleMessage Message = SampleMessage.Create();

    [Benchmark(Description = "Produce via outbox", OperationsPerInvoke = OperationsCount)]
    public async Task PublishAsync()
    {
        for (int chunk = 0; chunk < OperationsCount / ChunkSize; chunk++)
        {
            for (int i = 0; i < ChunkSize; i++)
            {
                await Api.PublishAsync(Message);
            }

            await Api.ProcessOutboxAsync(ChunkSize);
        }
    }

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Kafka,
        Produce = true,
        StoreToOutbox = true
    };

    protected override void OnHostStarted()
    {
        Api.PauseOutboxWorkerAsync().GetAwaiter().GetResult();

        WarmUpProducer(Message);
        Api.ProcessOutboxAsync(1).GetAwaiter().GetResult();
    }
}
