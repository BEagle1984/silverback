// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

/// <summary>
///     The base class of the benchmarks measuring the cost of consuming a ~200 B JSON message from a broker
///     (see <see cref="BrokerType" />). The messages are produced while the consumer is stopped, then the benchmark measures starting the
///     consumer and waiting until the subscriber received all of them.
/// </summary>
/// <remarks>
///     The derived classes configure the consumer and register <see cref="Counter" />.<see cref="MessageCounter.Increment" /> or
///     <see cref="CountAsync" /> as the subscriber.
/// </remarks>
public abstract class ConsumeBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    protected MessageCounter Counter { get; } = new();

    [Benchmark(Description = "Consume", OperationsPerInvoke = OperationsCount)]
    public async Task ConsumeAsync()
    {
        // The messages are produced once per iteration: those consumed before this invocation, or by a previous one of the same iteration,
        // would make the consumer look faster than it is
        if (Counter.ReceivedCount > 0)
            throw new InvalidOperationException("The consumer received some messages before the measurement.");

        await Api.StartConsumingAsync();
        await Counter.WaitAsync();
    }

    protected override void OnHostStarted() => PrepareAsync().GetAwaiter().GetResult();

    /// <summary>
    ///     Starts the activity the messages are produced under, if any.
    /// </summary>
    /// <returns>
    ///     The started activity, to be disposed by the caller, or <c>null</c>.
    /// </returns>
    protected virtual Activity? StartProduceActivity() => null;

    protected async Task CountAsync(IAsyncEnumerable<SampleMessage> messages)
    {
        await foreach (SampleMessage _ in messages)
        {
            Counter.Increment();
        }
    }

    private async Task PrepareAsync()
    {
        Counter.Reset(OperationsCount);

        await Api.StopConsumingAsync();

        using Activity? activity = StartProduceActivity();

        // Produced as a batch, since awaiting each message in turn would take minutes with a real broker (e.g. the Kafka producer
        // lingers before sending)
        await Api.PublishBatchAsync(Enumerable.Repeat(SampleMessage.Create(), OperationsCount));
    }
}
