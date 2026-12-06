// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

/// <summary>
///     The base class of the benchmarks running against a host with mocked brokers. A new host is started before every iteration and
///     disposed after it, so that the messages accumulated by the mocked topics never grow across iterations.
/// </summary>
/// <remarks>
///     The derived classes are expected to perform a bounded number of operations per invocation (see
///     <see cref="HostBenchmarkConfig" />).
/// </remarks>
[Config(typeof(HostBenchmarkConfig))]
[MemoryDiagnoser]
public abstract class HostBenchmark
{
    private IHost? _host;

    private IServiceScope? _scope;

    protected ISilverbackApi Api
    {
        get => field ?? throw new InvalidOperationException("The host is not started.");
        private set;
    }

    [IterationSetup]
    public void StartHost()
    {
        StopHost();

        // Silverback keeps some objects of the host (e.g. the producers) in concurrent bags, which store their items in thread-local
        // storage of the adding thread: started on the long-lived benchmark thread, every disposed host would stay referenced, with all
        // the messages of its mocked topics, until the end of the benchmark case
        ExceptionDispatchInfo? exception = null;
        Thread thread = new(
            () =>
            {
                try
                {
                    StartHostCore();
                }
                catch (Exception ex)
                {
                    exception = ExceptionDispatchInfo.Capture(ex);
                }
            });
        thread.Start();
        thread.Join();

        exception?.Throw();
    }

    [IterationCleanup]
    [GlobalCleanup]
    public void StopHost()
    {
        Api = null!;
        _scope?.Dispose();
        _scope = null;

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

    protected virtual void OnHostStarted()
    {
    }

    private void StartHostCore()
    {
        ScenarioSettings settings = CreateSettings();

        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        VersionComparisonRunner.Version.AddSilverback(builder.Services, settings);

        _host = builder.Build();
        _host.StartAsync().GetAwaiter().GetResult();

        _scope = _host.Services.CreateScope();
        Api = VersionComparisonRunner.Version.GetApi(_scope.ServiceProvider, settings);

        // Wait for the (mocked) connection, partitions assignment and subscription, otherwise their delay would be measured
        if (settings.Broker != MockedBroker.None)
            Api.WaitUntilConnectedAsync().GetAwaiter().GetResult();

        OnHostStarted();
    }
}
