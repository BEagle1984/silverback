// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

/// <summary>
///     The base class of the message bus benchmarks, which run against a single host started once for all the iterations.
/// </summary>
[SimpleJob]
[MemoryDiagnoser]
public abstract class BusBenchmark
{
    private IHost? _host;

    protected ISilverbackApi Api { get => field ?? throw new InvalidOperationException("The host is not started."); private set; }

    protected IServiceProvider Services => _host?.Services ?? throw new InvalidOperationException("The host is not started.");

    [GlobalSetup]
    public void Setup()
    {
        ScenarioSettings settings = CreateSettings();

        _host = Host.CreateDefaultBuilder()
            .ConfigureServices(
                services =>
                {
                    services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Error));
                    VersionComparisonRunner.Version.AddSilverback(services, settings);
                })
            .Build();

        _host.Start();

        Api = VersionComparisonRunner.Version.GetApi(_host.Services, settings);

        foreach (object message in CreateMessages())
        {
            Api.PublishHandledAsync(message).GetAwaiter().GetResult();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_host == null)
            return;

        try
        {
            _host.StopAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _host.Dispose();
            _host = null;
        }
    }

    protected abstract ScenarioSettings CreateSettings();

    /// <summary>
    ///     Creates a message of each type published by the benchmarks. They are published once before the measurement, which fails if no
    ///     subscriber handles one of them.
    /// </summary>
    /// <returns>
    ///     The messages.
    /// </returns>
    protected abstract IReadOnlyCollection<object> CreateMessages();
}
