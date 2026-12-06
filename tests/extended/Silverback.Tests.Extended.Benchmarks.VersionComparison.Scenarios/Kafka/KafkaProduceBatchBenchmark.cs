// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of producing ~200 B JSON messages to Kafka as a single batch (awaiting them all at the end),
///     enumerated from an <c>IEnumerable</c> or an <c>IAsyncEnumerable</c>.
/// </summary>
/// <remarks>
///     The benchmark methods are async, so that the execution context is restored when they return: Silverback keeps some state (e.g. the
///     producers of its host) in an <c>AsyncLocal</c> set synchronously while publishing a batch, which would otherwise leak into the next
///     iteration and make it use the producers of the disposed host.
/// </remarks>
public class KafkaProduceBatchBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    private static readonly SampleMessage Message = SampleMessage.Create();

    [Benchmark(Description = "Produce batch (IEnumerable)", OperationsPerInvoke = OperationsCount)]
    [SuppressMessage("Usage", "VSTHRD202:Avoid unnecessary async", Justification = "Restores the execution context (see remarks)")]
    public async Task PublishEnumerableAsync() => await Api.PublishBatchAsync(GetMessages());

    [Benchmark(Description = "Produce batch (IAsyncEnumerable)", OperationsPerInvoke = OperationsCount)]
    [SuppressMessage("Usage", "VSTHRD202:Avoid unnecessary async", Justification = "Restores the execution context (see remarks)")]
    public async Task PublishAsyncEnumerableAsync() => await Api.PublishBatchAsync(GetMessages().ToAsyncEnumerable());

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = BrokerType.Kafka,
        Produce = true
    };

    protected override void OnHostStarted() => WarmUpProducer(Message);

    // An iterator rather than a collection, so that the messages are enumerated lazily, as from a stream
    private static IEnumerable<SampleMessage> GetMessages()
    {
        for (int i = 0; i < OperationsCount; i++)
        {
            yield return Message;
        }
    }
}
