// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Kafka;

/// <summary>
///     Measures the cost of publishing a ~200 B JSON message to the in-memory outbox and producing it to the mocked Kafka broker via the
///     outbox worker: the benchmark stores all the messages, then waits until the worker has emptied the outbox.
/// </summary>
/// <remarks>
///     The worker produces the messages while they are being stored, so the measured time is the wall-clock time of storing and
///     producing them all, ending with the backlog of the worker after the last message is stored. Between its rounds the worker waits
///     <see cref="ScenarioSettings.OutboxWorkerInterval" /> (rounded up to the timer resolution, about 15 ms on Windows), and it awaits the
///     delivery reports of each round, which some mocked producers delay (by 10 ms in 5.10.0).
/// </remarks>
public class MockedKafkaOutboxBenchmark : HostBenchmark
{
    private const int OperationsCount = 30000;

    private static readonly SampleMessage Message = SampleMessage.Create();

    private static readonly TimeSpan PollingInterval = TimeSpan.FromMilliseconds(1);

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    [Benchmark(Description = "Produce via outbox", OperationsPerInvoke = OperationsCount)]
    public async Task PublishAsync()
    {
        for (int i = 0; i < OperationsCount; i++)
        {
            await Api.PublishAsync(Message);
        }

        await WaitUntilOutboxIsEmptyAsync();
    }

    protected override ScenarioSettings CreateSettings() => new()
    {
        Broker = MockedBroker.Kafka,
        Produce = true,
        StoreToOutbox = true
    };

    // The testing helper's wait polls every 50 ms, which would add up to 50 ms to each iteration, while a Task.Delay can't wait less
    // than the timer resolution: spin between the checks instead, few enough not to add measurable allocations
    private async Task WaitUntilOutboxIsEmptyAsync()
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        while (!await Api.IsOutboxEmptyAsync())
        {
            if (stopwatch.Elapsed > Timeout)
                throw new TimeoutException("The outbox wasn't emptied within the timeout.");

            TimeSpan nextCheck = stopwatch.Elapsed + PollingInterval;

            while (stopwatch.Elapsed < nextCheck)
            {
                Thread.Yield();
            }
        }
    }
}
