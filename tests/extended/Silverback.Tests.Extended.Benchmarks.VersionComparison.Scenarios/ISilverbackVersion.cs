// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     The Silverback setup of the scenarios, implemented by each version comparison project against the public API of its Silverback
///     version.
/// </summary>
/// <remarks>
///     The scenarios don't reference Silverback, so that the same scenario code runs against every version. Only the implementations of
///     this interface and of <see cref="ISilverbackApi" /> are ported to each version.
/// </remarks>
public interface ISilverbackVersion
{
    /// <summary>
    ///     Adds Silverback to the services, configured as described by the settings.
    /// </summary>
    /// <param name="services">
    ///     The services of the host.
    /// </param>
    /// <param name="settings">
    ///     The settings of the scenario.
    /// </param>
    void AddSilverback(IServiceCollection services, ScenarioSettings settings);

    /// <summary>
    ///     Gets the Silverback operations of the scenario, once the host is started.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The service provider to resolve the publisher, the broker clients and the testing helpers from.
    /// </param>
    /// <param name="settings">
    ///     The settings of the scenario, as passed to <see cref="AddSilverback" />.
    /// </param>
    /// <returns>
    ///     The <see cref="ISilverbackApi" />.
    /// </returns>
    ISilverbackApi GetApi(IServiceProvider serviceProvider, ScenarioSettings settings);

    /// <summary>
    ///     Prepares the real broker for a new host, before the host is built (e.g. creates the Kafka topic).
    /// </summary>
    /// <param name="settings">
    ///     The settings of the scenario, with the <see cref="ScenarioSettings.RealBrokerEndpoint" /> set.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task PrepareRealBrokerAsync(ScenarioSettings settings);

    /// <summary>
    ///     Deletes what <see cref="PrepareRealBrokerAsync" /> created for a host (e.g. the Kafka topic), after the host is disposed.
    /// </summary>
    /// <param name="settings">
    ///     The settings that were passed to <see cref="PrepareRealBrokerAsync" />.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task CleanUpRealBrokerAsync(ScenarioSettings settings);
}
