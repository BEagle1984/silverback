// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.V5_10_0;

internal static class Program
{
    // The scenarios are selected by the command line, e.g. --filter "*MediatorBenchmark*" (without arguments, the switcher asks which
    // ones to run)
    private static void Main(string[] args) => VersionComparisonRunner.Run(new SilverbackVersion(), args);
}
