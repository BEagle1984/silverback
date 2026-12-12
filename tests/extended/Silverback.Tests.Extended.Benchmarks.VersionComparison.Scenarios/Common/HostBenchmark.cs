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
///     The base class of the benchmarks running against a host connected to a broker, mocked or real (see <see cref="BrokerType" />). A new
///     host is started before every iteration and disposed after it, so that the messages accumulated by the mocked topics never grow
///     across iterations. With a real broker, each host uses its own topic.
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

    private ISilverbackApi? _api;

    private ScenarioSettings? _realBrokerSettings;

    protected ISilverbackApi Api => _api ?? throw new InvalidOperationException("The host is not started.");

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
        try
        {
            DisposeHost();
        }
        finally
        {
            CleanUpRealBroker();
        }
    }

    protected abstract ScenarioSettings CreateSettings();

    protected virtual void OnHostStarted()
    {
    }

    /// <summary>
    ///     Publishes the message once before the measurement, so that the first measured message doesn't include the initialization of
    ///     the producer (e.g. the lookup of the topic metadata by the Kafka client). It fails if no producer endpoint handles the message.
    /// </summary>
    /// <param name="message">
    ///     The message to publish.
    /// </param>
    protected void WarmUpProducer(SampleMessage message) => Api.PublishHandledAsync(message).GetAwaiter().GetResult();

    private void StartHostCore()
    {
        ScenarioSettings settings = CreateSettings();

        if (VersionComparisonRunner.UseRealBrokers)
        {
            settings.UseRealBroker();
            VersionComparisonRunner.Version.PrepareRealBrokerAsync(settings).GetAwaiter().GetResult();
            _realBrokerSettings = settings;
        }

        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        VersionComparisonRunner.Version.AddSilverback(builder.Services, settings);

        _host = builder.Build();
        _host.StartAsync().GetAwaiter().GetResult();

        _scope = _host.Services.CreateScope();
        _api = VersionComparisonRunner.Version.GetApi(_scope.ServiceProvider, settings);

        // Wait for the connection, partitions assignment and subscription, otherwise their delay would be measured
        _api.WaitUntilConnectedAsync().GetAwaiter().GetResult();

        OnHostStarted();
    }

    private void DisposeHost()
    {
        _api = null;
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

    // Deletes the topic of the host, otherwise the topics and their messages would pile up on the broker during the whole run
    private void CleanUpRealBroker()
    {
        if (_realBrokerSettings == null)
            return;

        ScenarioSettings settings = _realBrokerSettings;
        _realBrokerSettings = null;
        VersionComparisonRunner.Version.CleanUpRealBrokerAsync(settings).GetAwaiter().GetResult();
    }
}
