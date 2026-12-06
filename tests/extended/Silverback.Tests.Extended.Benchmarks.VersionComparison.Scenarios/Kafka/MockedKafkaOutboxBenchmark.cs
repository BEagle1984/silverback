// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of publishing a ~200 B JSON message to the in-memory outbox and producing it to the mocked Kafka broker via the
///     outbox worker: the benchmark stores a chunk of messages, runs the worker until the outbox is empty, and repeats.
/// </summary>
/// <remarks>
///     The scheduled processing of the worker is paused, so that storing and producing never overlap and the interval of the worker
///     isn't measured. The worker reads and produces the messages in batches of the default size (1000), and awaits the delivery
///     reports of each batch before removing its messages from the outbox. The in-memory outbox keeps the messages in a list and
///     removes each one with a linear search and a shift of the following ones, so the chunks match the batch size: with all the
///     messages stored at once, the cost per message would grow with <see cref="OperationsCount" />.
/// </remarks>
public class MockedKafkaOutboxBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    private const int ChunkSize = 1000;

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

            await Api.ProcessOutboxAsync();
        }
    }

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = MockedBroker.Kafka,
        Produce = true,
        StoreToOutbox = true
    };

    protected override void OnHostStarted() => Api.PauseOutboxWorkerAsync().AsTask().GetAwaiter().GetResult();
}
