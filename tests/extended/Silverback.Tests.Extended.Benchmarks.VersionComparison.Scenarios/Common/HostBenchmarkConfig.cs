// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

/// <summary>
///     The configuration of the benchmarks running on a fresh host for every iteration (see <see cref="HostBenchmark" />).
/// </summary>
/// <remarks>
///     Each iteration is a single invocation (<c>RunStrategy.Monitoring</c>) performing <c>OperationsPerInvoke</c> operations, so that
///     the mocked topics grow only by a bounded amount before the host is discarded. The operations are messages, so the <c>Op/s</c>
///     column shows the messages per second. Since some iterations can take about twice as long as the others (e.g. because of a
///     garbage collection), the median is shown next to the mean.
/// </remarks>
public sealed class HostBenchmarkConfig : ManualConfig
{
    public HostBenchmarkConfig()
    {
        AddJob(Job.Default.WithStrategy(RunStrategy.Monitoring).WithWarmupCount(25).WithIterationCount(15));
        AddColumn(StatisticColumn.Median, StatisticColumn.OperationsPerSecond);
    }
}
