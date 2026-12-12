// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Mediator;

/// <summary>
///     Measures the cost of publishing a message through five behaviors that only call the next handler, also in a new scope for every
///     message, like the consumer does for every consumed message.
/// </summary>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Local", Justification = "Test code")]
public class MediatorBehaviorsBenchmark : BusBenchmark
{
    [Benchmark(Description = "PublishAsync through 5 behaviors")]
    public Task PublishAsync() => Api.PublishAsync(new BehaviorsEvent("Test"));

    [Benchmark(Description = "PublishAsync through 5 behaviors in a new scope")]
    public async Task PublishInNewScopeAsync()
    {
        using IServiceScope scope = Services.CreateScope();
        await Api.PublishAsync(scope.ServiceProvider, new BehaviorsEvent("Test"));
    }

    protected override ScenarioSettings CreateSettings() => new()
    {
        SingletonSubscribers = [typeof(LoggingSyncSubscriber<BehaviorsEvent, MediatorBehaviorsBenchmark>)],
        PassThroughBehaviorsCount = 5
    };

    protected override IReadOnlyCollection<object> CreateMessages() => [new BehaviorsEvent("Test")];

    private record BehaviorsEvent(string Text);
}
