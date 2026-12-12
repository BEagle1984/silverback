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
using BenchmarkDotNet.ConsoleArguments;
using BenchmarkDotNet.ConsoleArguments.ListBenchmarks;
using BenchmarkDotNet.Filters;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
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
    ///     Runs the scenarios selected by the command line, e.g. <c>--filter "*MediatorBenchmark*"</c>. The additional <c>--smoke</c>
    ///     argument runs each selected scenario once, just to prove that it runs. The <c>--real-brokers</c> argument runs the broker
    ///     scenarios against real brokers in Docker containers instead of the mocks.
    /// </summary>
    /// <remarks>
    ///     The scenarios must be selected with <c>--filter</c> or another filter (e.g. <c>--anyCategories</c>). Each benchmark class runs
    ///     in its own process: the scenarios run in process, and the JIT, heap and thread pool state left by the previous scenarios would
    ///     otherwise skew the times of the next ones. The results are written to a folder per version (e.g.
    ///     <c>BenchmarkDotNet.Artifacts/V5_10_2</c>), also below the path passed with <c>--artifacts</c>, since all versions run the same
    ///     benchmark types. With <c>--real-brokers</c>, they are written below a <c>RealBrokers</c> folder (e.g.
    ///     <c>BenchmarkDotNet.Artifacts/RealBrokers/V5_10_2</c>), and the message bus scenarios, which connect to no broker, are left out.
    ///     The benchmark process then runs in a container on the network of the brokers (see <see cref="RealBrokersEnvironment" />), which
    ///     can't read response files. The informational commands (<c>--list</c>, <c>--info</c>, <c>--help</c> and <c>--version</c>) run in
    ///     this process, without starting the brokers.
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

        // Parsed as the switcher parses them, so that the selection of the classes (e.g. with --anyCategories), the informational commands
        // and the artifacts option are recognized in every form the switcher accepts
        AccumulationLogger parserLogger = new();
        (bool isValid, IConfig? parsedConfig, CommandLineOptions? options) = ConfigParser.Parse([.. switcherArgs], parserLogger);

        // The parser returns no options for --help and --version (recognized only on the command line, not in a response file), as for the
        // invalid arguments, which can include them too. Only its output tells them apart.
        bool isInformational = options == null
            ? switcherArgs.Exists(IsHelpOrVersion) && !parserLogger.GetLog().Contains("ERROR(S):", StringComparison.Ordinal)
            : options.PrintInformation || options.ListBenchmarkCaseMode != ListBenchmarkCaseMode.Disabled;

        // Invalid arguments are left to the switcher, which prints the help, while the informational commands run nothing, so they need
        // neither the brokers nor a process per class
        if (!isValid || parsedConfig == null || options == null || isInformational)
        {
            RunInProcess(BenchmarkSwitcher.FromTypes([.. GetBenchmarkTypes()]), switcherArgs, smoke, artifactsPath, isInformational);
            return;
        }

        // Any form of the artifacts option still parsed here would override the version folder
        if (options.ArtifactsDirectory != null)
        {
            Console.Error.WriteLine($"Pass the artifacts path on the command line, as {ArtifactsArgument} <path>.");
            Environment.ExitCode = 1;
            return;
        }

        IFilter[] filters = [.. parsedConfig.GetFilters()];

        // The switcher would otherwise ask which scenarios to run, and run them all in this process
        if (filters.Length == 0)
        {
            Console.Error.WriteLine($"Select the scenarios to run, e.g. with {FilterArgument} \"*\" to run them all.");
            Environment.ExitCode = 1;
            return;
        }

        if (UseRealBrokers && !inBrokersNetwork)
        {
            RunInBrokersNetwork(args, filters, artifactsPath);
        }
        else if (benchmarkTypeName != null)
        {
            Type benchmarkType = typeof(VersionComparisonRunner).Assembly.GetType(benchmarkTypeName, throwOnError: true)!;
            RunInProcess(BenchmarkSwitcher.FromTypes([benchmarkType]), switcherArgs, smoke, artifactsPath, isInformational: false);
        }
        else
        {
            RunIsolated(args, filters);
        }
    }

    private static void RunInProcess(
        BenchmarkSwitcher switcher,
        List<string> switcherArgs,
        bool smoke,
        string artifactsPath,
        bool isInformational)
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

        if (isInformational)
            return;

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

    private static void RunInBrokersNetwork(string[] args, IFilter[] filters, string artifactsPath)
    {
        if (args.Any(arg => arg.StartsWith('@')))
        {
            Console.Error.WriteLine("The real brokers don't support response files, which the container can't read.");
            Environment.ExitCode = 1;
            return;
        }

        if (GetSelectedBenchmarkTypes(filters).Count == 0)
        {
            ReportNoMatch(args);
            return;
        }

        List<string> containerArgs = NormalizeArguments(args);
        RemoveOption(containerArgs, ArtifactsArgument);
        containerArgs.AddRange([InBrokersNetworkArgument, ArtifactsArgument, RealBrokersEnvironment.ContainerArtifactsPath]);

        if (RealBrokersEnvironment.RunAsync(containerArgs, artifactsPath).GetAwaiter().GetResult() != 0)
            Environment.ExitCode = 1;
    }

    private static void RunIsolated(string[] args, IFilter[] filters)
    {
        List<Type> benchmarkTypes = GetSelectedBenchmarkTypes(filters);

        if (benchmarkTypes.Count == 0)
        {
            ReportNoMatch(args);
            return;
        }

        List<string> failedTypeNames = [];

        foreach (Type benchmarkType in benchmarkTypes)
        {
            if (RunChildProcess([.. args, BenchmarkTypeArgument, benchmarkType.FullName!]) != 0)
                failedTypeNames.Add(benchmarkType.Name);
        }

        if (failedTypeNames.Count > 0)
        {
            Console.Error.WriteLine($"Failed: {string.Join(", ", failedTypeNames)}");
            Environment.ExitCode = 1;
        }
    }

    private static void ReportNoMatch(string[] args)
    {
        Console.Error.WriteLine($"No benchmark matches the arguments: {string.Join(" ", args)}");
        Environment.ExitCode = 1;
    }

    private static List<Type> GetSelectedBenchmarkTypes(IFilter[] filters)
    {
        IFilter[] selectionFilters = [.. filters, new SimpleFilter(MatchesBrokersMode)];

        return
        [
            .. GetBenchmarkTypes().Where(
                benchmarkType => BenchmarkConverter.TypeToBenchmarks(benchmarkType).BenchmarksCases
                    .Any(benchmarkCase => selectionFilters.All(filter => filter.Predicate(benchmarkCase))))
        ];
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

    // BenchmarkDotNet also accepts the -a alias and the --artifacts=value form, which would bypass the version folder (Run rejects the
    // other forms, e.g. -a<path>)
    private static List<string> NormalizeArguments(IEnumerable<string> args)
    {
        List<string> normalizedArgs = [];

        foreach (string arg in args)
        {
            if (arg.Equals("-a", StringComparison.OrdinalIgnoreCase))
            {
                normalizedArgs.Add(ArtifactsArgument);
            }
            else if (arg.StartsWith(ArtifactsArgument + "=", StringComparison.OrdinalIgnoreCase))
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

    private static bool IsHelpOrVersion(string arg) =>
        arg.Equals("--help", StringComparison.OrdinalIgnoreCase) || arg.Equals("--version", StringComparison.OrdinalIgnoreCase);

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

    private static string GetVersionName(ISilverbackVersion version)
    {
        string assemblyName = version.GetType().Assembly.GetName().Name ?? "Unknown";

        return assemblyName[(assemblyName.LastIndexOf('.') + 1)..];
    }
}
