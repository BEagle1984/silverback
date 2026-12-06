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

    private const string SmokeArgument = "--smoke";

    private const string RealBrokersArgument = "--real-brokers";

    // Passed to the benchmark process started in a container on the network of the real brokers
    private const string InBrokersNetworkArgument = "--in-brokers-network";

    private const string ArtifactsArgument = "--artifacts";

    private const string FilterArgument = "--filter";

    private const string BenchmarkTypeArgument = "--benchmark-type";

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
    ///     Runs the scenarios selected by the command line, e.g. <c>--filter "*MediatorBenchmark*"</c> (without arguments, the switcher
    ///     asks which ones to run). The additional <c>--smoke</c> argument runs each selected scenario once, just to prove that it runs.
    ///     The <c>--real-brokers</c> argument runs the broker scenarios against real brokers in Docker containers instead of the mocks.
    /// </summary>
    /// <remarks>
    ///     When the scenarios are selected with <c>--filter</c>, each benchmark class runs in its own process: the scenarios run in
    ///     process, and the JIT, heap and thread pool state left by the previous scenarios would otherwise skew the times of the next ones.
    ///     The results are written to a folder per version (e.g. <c>BenchmarkDotNet.Artifacts/V5_10_2</c>), also below the path passed
    ///     with <c>--artifacts</c>, since all versions run the same benchmark types. With <c>--real-brokers</c>, they are written below a
    ///     <c>RealBrokers</c> folder (e.g. <c>BenchmarkDotNet.Artifacts/RealBrokers/V5_10_2</c>), and the message bus scenarios, which
    ///     connect to no broker, are left out. The real brokers need <c>--filter</c>, since the benchmark process then runs in a container
    ///     on the network of the brokers (see <see cref="RealBrokersEnvironment" />), where the switcher can't ask which scenarios to run.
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

        List<string> switcherArgs = NormalizeArguments(args);
        bool smoke = RemoveFlag(switcherArgs, SmokeArgument);
        UseRealBrokers = RemoveFlag(switcherArgs, RealBrokersArgument);
        bool inBrokersNetwork = RemoveFlag(switcherArgs, InBrokersNetworkArgument);
        string artifactsPath = RemoveOption(switcherArgs, ArtifactsArgument) ?? DefaultConfig.Instance.ArtifactsPath;
        string? benchmarkTypeName = RemoveOption(switcherArgs, BenchmarkTypeArgument);
        string[] filters = GetOptionValues(switcherArgs, FilterArgument);

        if (UseRealBrokers && !inBrokersNetwork)
        {
            RunInBrokersNetwork(args, filters, artifactsPath);
        }
        else if (benchmarkTypeName != null)
        {
            Type benchmarkType = typeof(VersionComparisonRunner).Assembly.GetType(benchmarkTypeName, throwOnError: true)!;
            RunInProcess(BenchmarkSwitcher.FromTypes([benchmarkType]), switcherArgs, smoke, artifactsPath);
        }
        else if (filters.Length > 0)
        {
            RunIsolated(args, filters);
        }
        else
        {
            RunInProcess(BenchmarkSwitcher.FromTypes([.. GetBenchmarkTypes()]), switcherArgs, smoke, artifactsPath);
        }
    }

    private static void RunInProcess(
        BenchmarkSwitcher switcher,
        List<string> switcherArgs,
        bool smoke,
        string artifactsPath)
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
            .AddFilter(new SimpleFilter(MatchesBrokersMode))
            .WithArtifactsPath(versionArtifactsPath);

        Summary[] summaries = [.. switcher.Run([.. switcherArgs], config)];

        if (!summaries.Any(summary => summary.Reports.Any()))
        {
            Console.Error.WriteLine("No benchmark ran.");
            Environment.ExitCode = 1;
        }
        else if (summaries.Any(summary => summary.HasCriticalValidationErrors || summary.Reports.Any(report => !report.Success)))
        {
            Environment.ExitCode = 1;
        }
    }

    private static void RunInBrokersNetwork(string[] args, string[] filters, string artifactsPath)
    {
        if (filters.Length == 0)
        {
            Console.Error.WriteLine($"The real brokers need {FilterArgument}, since the scenarios can't be selected interactively.");
            Environment.ExitCode = 1;
            return;
        }

        List<string> containerArgs = NormalizeArguments(args);
        RemoveOption(containerArgs, ArtifactsArgument);
        containerArgs.AddRange([InBrokersNetworkArgument, ArtifactsArgument, RealBrokersEnvironment.ContainerArtifactsPath]);

        if (RealBrokersEnvironment.RunAsync(containerArgs, artifactsPath).GetAwaiter().GetResult() != 0)
            Environment.ExitCode = 1;
    }

    private static void RunIsolated(string[] args, string[] filters)
    {
        GlobFilter filter = new(filters);
        bool anyMatch = false;
        List<string> failedTypeNames = [];

        foreach (Type benchmarkType in GetBenchmarkTypes())
        {
            if (!BenchmarkConverter.TypeToBenchmarks(benchmarkType).BenchmarksCases
                    .Any(benchmarkCase => filter.Predicate(benchmarkCase) && MatchesBrokersMode(benchmarkCase)))
            {
                continue;
            }

            anyMatch = true;

            if (RunChildProcess([.. args, BenchmarkTypeArgument, benchmarkType.FullName!]) != 0)
                failedTypeNames.Add(benchmarkType.Name);
        }

        if (!anyMatch)
        {
            Console.Error.WriteLine($"No benchmark matches the filter: {string.Join(" ", filters)}");
            Environment.ExitCode = 1;
        }
        else if (failedTypeNames.Count > 0)
        {
            Console.Error.WriteLine($"Failed: {string.Join(", ", failedTypeNames)}");
            Environment.ExitCode = 1;
        }
    }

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

    // BenchmarkDotNet also accepts the -f and -a aliases and the --option=value form, which would bypass the isolation and the version
    // folder
    private static List<string> NormalizeArguments(IEnumerable<string> args)
    {
        List<string> normalizedArgs = [];

        foreach (string arg in args)
        {
            if (arg.Equals("-f", StringComparison.Ordinal))
            {
                normalizedArgs.Add(FilterArgument);
            }
            else if (arg.Equals("-a", StringComparison.Ordinal))
            {
                normalizedArgs.Add(ArtifactsArgument);
            }
            else if (arg.StartsWith(FilterArgument + "=", StringComparison.OrdinalIgnoreCase) ||
                     arg.StartsWith(ArtifactsArgument + "=", StringComparison.OrdinalIgnoreCase))
            {
                int separatorIndex = arg.IndexOf('=', StringComparison.Ordinal);
                normalizedArgs.Add(arg[..separatorIndex]);
                normalizedArgs.Add(arg[(separatorIndex + 1)..]);
            }
            else
            {
                normalizedArgs.Add(arg);
            }
        }

        return normalizedArgs;
    }

    private static bool RemoveFlag(List<string> args, string flag) =>
        args.RemoveAll(arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase)) > 0;

    private static string? RemoveOption(List<string> args, string option)
    {
        int index = args.FindIndex(arg => arg.Equals(option, StringComparison.OrdinalIgnoreCase));

        if (index < 0 || index == args.Count - 1)
            return null;

        string value = args[index + 1];
        args.RemoveRange(index, 2);

        return value;
    }

    private static string[] GetOptionValues(List<string> args, string option)
    {
        int index = args.FindIndex(arg => arg.Equals(option, StringComparison.OrdinalIgnoreCase));

        return index < 0 ? [] : [.. args.Skip(index + 1).TakeWhile(arg => !arg.StartsWith('-'))];
    }

    private static string GetVersionName(ISilverbackVersion version)
    {
        string assemblyName = version.GetType().Assembly.GetName().Name ?? "Unknown";

        return assemblyName[(assemblyName.LastIndexOf('.') + 1)..];
    }
}
