// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Filters;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     Runs the scenarios selected by the command line against the Silverback version of the calling project.
/// </summary>
public static class VersionComparisonRunner
{
    /// <summary>
    ///     The category of the benchmarks that run only against the mocked brokers.
    /// </summary>
    internal const string MockedBrokersCategory = "MockedBrokers";

    /// <summary>
    ///     The category of the benchmarks that run only against the real brokers (e.g. with fewer operations per iteration).
    /// </summary>
    internal const string RealBrokersCategory = "RealBrokers";

    private const string Usage =
        """
        Usage: --filter <pattern>... [--list] [--smoke] [--real-brokers] [--artifacts <path>]

          --filter        Selects the scenarios by name, e.g. --filter "*Kafka*" "*Mqtt*", or --filter "*" for all of them
          --list          Only prints the names of the selected scenarios
          --smoke         Runs each scenario once, just to prove that it runs
          --real-brokers  Runs the broker scenarios against real brokers in Docker containers instead of the mocks
          --artifacts     The path the results are written to, in a folder per version
          --help          Prints this text
        """;

    private const string RealBrokersArtifactsFolder = "RealBrokers";

    // Fewer warmup iterations with real brokers, whose iterations take seconds: the code is jitted within the first ones anyway
    private const int RealBrokersWarmupCount = 5;

    internal static ISilverbackVersion Version
    {
        get => field ??
               throw new InvalidOperationException($"The scenarios must be run via {nameof(VersionComparisonRunner)}.{nameof(Run)}.");
        private set;
    }

    internal static bool UseRealBrokers { get; private set; }

    internal static string EntryAssemblyPath =>
        Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("The entry assembly is unknown.");

    /// <summary>
    ///     Runs the scenarios selected by the command line, e.g. <c>--filter "*MediatorBenchmark*"</c>. Only the arguments
    ///     printed by <c>--help</c> are supported, since many of the other BenchmarkDotNet options would change what the scenarios measure.
    /// </summary>
    /// <remarks>
    ///     Each benchmark class runs in its own process: the scenarios run in process, and the JIT, heap and thread pool state left by the
    ///     previous scenarios would otherwise skew the times of the next ones. The results are written to a folder per version (e.g.
    ///     <c>BenchmarkDotNet.Artifacts/V5_10_2</c>), since all versions run the same benchmark types. With <c>--real-brokers</c>, they
    ///     are written below a <c>RealBrokers</c> folder (e.g. <c>BenchmarkDotNet.Artifacts/RealBrokers/V5_10_2</c>), and the message bus
    ///     scenarios, which connect to no broker, are left out. The benchmark process then runs in a container on the network of the
    ///     brokers (see <see cref="RealBrokersEnvironment" />).
    /// </remarks>
    /// <param name="version">
    ///     The <see cref="ISilverbackVersion" /> of the calling project.
    /// </param>
    /// <param name="args">
    ///     The command line arguments.
    /// </param>
    public static void Run(ISilverbackVersion version, string[] args)
    {
        Version = version;

        List<string> patterns = [];
        string artifactsPath = DefaultConfig.Instance.ArtifactsPath;
        string? benchmarkTypeName = null;
        bool list = false;
        bool smoke = false;
        bool inBrokersNetwork = false;
        Queue<string> remainingArgs = new(args);

        while (remainingArgs.TryDequeue(out string? arg))
        {
            switch (arg)
            {
                case "--filter" when HasValue():
                    while (HasValue())
                    {
                        patterns.Add(remainingArgs.Dequeue());
                    }

                    break;
                case "--artifacts" when HasValue():
                    artifactsPath = remainingArgs.Dequeue();
                    break;
                case "--list":
                    list = true;
                    break;
                case "--smoke":
                    smoke = true;
                    break;
                case "--real-brokers":
                    UseRealBrokers = true;
                    break;
                case "--in-brokers-network": // Added for the process started in a container on the network of the real brokers
                    inBrokersNetwork = true;
                    break;
                case "--benchmark-type" when HasValue(): // Added for the child process running a single benchmark class
                    benchmarkTypeName = remainingArgs.Dequeue();
                    break;
                case "--help":
                    Console.WriteLine(Usage);
                    return;
                default:
                    Fail($"The argument {arg} is unknown or misses its value.{Environment.NewLine}{Usage}");
                    return;
            }
        }

        GlobFilter filter = new([.. patterns]);
        List<BenchmarkCase> benchmarkCases = GetSelectedBenchmarkCases(filter, benchmarkTypeName);

        if (benchmarkCases.Count == 0)
            Fail($"No scenario is selected.{Environment.NewLine}{Usage}");
        else if (list)
            PrintNames(benchmarkCases);
        else if (UseRealBrokers && !inBrokersNetwork)
            RunInBrokersNetwork(args, artifactsPath);
        else if (benchmarkTypeName != null)
            RunInProcess(benchmarkCases[0].Descriptor.Type, filter, smoke, artifactsPath);
        else
            RunIsolated(benchmarkCases, args);

        bool HasValue() => remainingArgs.TryPeek(out string? value) && !value.StartsWith('-');
    }

    private static void RunInProcess(Type benchmarkType, GlobFilter filter, bool smoke, string artifactsPath)
    {
        // The benchmarks run in process: the project that BenchmarkDotNet would otherwise generate imports the central package versions
        // of the repository, which pin the Silverback packages to the current version and break the projects referencing an older one.
        // The job is a mutator, so that it applies on top of the job of each benchmark class. The timeout of each benchmark case is raised
        // from the default 5 minutes, which a broker scenario (about 40 hosts per case) could exceed on a slower machine.
        Job job = (smoke ? Job.Dry : Job.Default).WithToolchain(new InProcessEmitToolchain(TimeSpan.FromHours(1), logOutput: true));

        if (UseRealBrokers && !smoke)
            job = job.WithWarmupCount(RealBrokersWarmupCount);

        string versionArtifactsPath = UseRealBrokers
            ? Path.Combine(artifactsPath, RealBrokersArtifactsFolder, GetVersionName(Version))
            : Path.Combine(artifactsPath, GetVersionName(Version));
        IConfig config = DefaultConfig.Instance
            .AddJob(job.AsMutator())
            .AddFilter(new SimpleFilter(MatchesBrokersMode), filter)
            .WithArtifactsPath(versionArtifactsPath);

        Summary summary = BenchmarkRunner.Run(benchmarkType, config);

        if (summary.HasCriticalValidationErrors || summary.Reports.IsEmpty || summary.Reports.Any(report => !report.Success))
            Environment.ExitCode = 1;
    }

    private static void RunInBrokersNetwork(string[] args, string artifactsPath)
    {
        // The last --artifacts wins: the path on the host is mounted as the one in the container
        string[] containerArgs = [.. args, "--artifacts", RealBrokersEnvironment.ContainerArtifactsPath, "--in-brokers-network"];

        if (RealBrokersEnvironment.RunAsync(containerArgs, artifactsPath).GetAwaiter().GetResult() != 0)
            Environment.ExitCode = 1;
    }

    private static void RunIsolated(List<BenchmarkCase> benchmarkCases, string[] args)
    {
        List<string> failedTypeNames = [];

        foreach (Type benchmarkType in benchmarkCases.Select(benchmarkCase => benchmarkCase.Descriptor.Type).Distinct())
        {
            if (RunChildProcess([.. args, "--benchmark-type", benchmarkType.FullName!]) != 0)
                failedTypeNames.Add(benchmarkType.Name);
        }

        if (failedTypeNames.Count > 0)
            Fail($"Failed: {string.Join(", ", failedTypeNames)}");
    }

    private static void PrintNames(List<BenchmarkCase> benchmarkCases)
    {
        foreach (string name in benchmarkCases.Select(benchmarkCase => benchmarkCase.Descriptor.GetFilterName()).Distinct())
        {
            Console.WriteLine(name);
        }
    }

    private static void Fail(string message)
    {
        Console.Error.WriteLine(message);
        Environment.ExitCode = 1;
    }

    private static List<BenchmarkCase> GetSelectedBenchmarkCases(GlobFilter filter, string? benchmarkTypeName) =>
    [
        .. GetBenchmarkTypes()
            .Where(benchmarkType => benchmarkTypeName == null || benchmarkType.FullName == benchmarkTypeName)
            .SelectMany(benchmarkType => BenchmarkConverter.TypeToBenchmarks(benchmarkType).BenchmarksCases)
            .Where(benchmarkCase => MatchesBrokersMode(benchmarkCase) && filter.Predicate(benchmarkCase))
    ];

    private static IEnumerable<Type> GetBenchmarkTypes() =>
        typeof(VersionComparisonRunner).Assembly.GetTypes()
            .Where(type => type is { IsPublic: true, IsAbstract: false })
            .Where(type => type.GetMethods().Any(method => method.IsDefined(typeof(BenchmarkAttribute))))
            .Where(type => !UseRealBrokers || type.IsSubclassOf(typeof(HostBenchmark)))
            .OrderBy(type => type.FullName, StringComparer.Ordinal);

    private static bool MatchesBrokersMode(BenchmarkCase benchmarkCase) =>
        !benchmarkCase.Descriptor.HasCategory(UseRealBrokers ? MockedBrokersCategory : RealBrokersCategory);

    private static int RunChildProcess(IEnumerable<string> args)
    {
        string processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The process path is unknown.");
        ProcessStartInfo startInfo = new(processPath)
        {
            UseShellExecute = false
        };

        // When started via "dotnet <assembly>", the child is started the same way
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            startInfo.ArgumentList.Add(EntryAssemblyPath);

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("The process could not be started.");
        process.WaitForExit();

        return process.ExitCode;
    }

    private static string GetVersionName(ISilverbackVersion version)
    {
        string assemblyName = version.GetType().Assembly.GetName().Name ?? "Unknown";

        return assemblyName[(assemblyName.LastIndexOf('.') + 1)..];
    }
}
