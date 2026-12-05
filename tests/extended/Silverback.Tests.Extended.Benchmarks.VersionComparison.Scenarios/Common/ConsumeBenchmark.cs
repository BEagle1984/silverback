// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

/// <summary>
///     The base class of the benchmarks measuring the cost of consuming a ~200 B JSON message from a mocked broker, which stands in for
///     the client library. The messages are produced while the consumer is stopped, then the benchmark measures starting the consumer
///     (reconnecting the client with MQTT) and waiting until the subscriber received all of them.
/// </summary>
/// <remarks>
///     The derived classes configure the consumer and register <see cref="Counter" />.<see cref="MessageCounter.Increment" /> or
///     <see cref="CountAsync" /> as the subscriber.
/// </remarks>
public abstract class ConsumeBenchmark : HostBenchmark
{
    protected const int OperationsCount = 30000;

    protected MessageCounter Counter { get; } = new();

    [Benchmark(Description = "Consume", OperationsPerInvoke = OperationsCount)]
    public async Task ConsumeAsync()
    {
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

        SampleMessage message = SampleMessage.Create();

        using Activity? activity = StartProduceActivity();

        for (int i = 0; i < OperationsCount; i++)
        {
            await Api.PublishAsync(message);
        }
    }
}
