// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Mediator;

/// <summary>
///     Measures the cost of publishing a message to sync and async subscribers through the message bus, with the scenarios of the
///     v5.0.0 vs. v4.6.2 comparison. The calls go through <see cref="ISilverbackApi" />, so the times aren't comparable with the
///     published v5.0.0 vs. v4.6.2 numbers.
/// </summary>
/// <remarks>
///     Silverback subscribes each subscriber type only once, so the "multiple sync subscribers" and "multiple async subscribers"
///     scenarios, which register the same type three times, invoke a single subscriber. The registrations match the ones of the 4.6.2
///     scenarios, for the continuity of the comparison.
/// </remarks>
[SimpleJob]
[MemoryDiagnoser]
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Local", Justification = "Test code")]
public class MediatorBenchmark : BusBenchmark
{
    [Benchmark(Description = "Publish with single sync subscriber")]
    public void PublishSingleSyncSubscriber() => Api.Publish(new SingleSyncSubscriberEvent("Test"));

    [Benchmark(Description = "Publish with single async subscriber")]
    public void PublishSingleAsyncSubscriber() => Api.Publish(new SingleAsyncSubscriberEvent("Test"));

    [Benchmark(Description = "Publish with multiple sync subscribers")]
    public void PublishMultipleSyncSubscribers() => Api.Publish(new MultipleSyncSubscribersEvent("Test"));

    [Benchmark(Description = "Publish with multiple async subscribers")]
    public void PublishMultipleAsyncSubscribers() => Api.Publish(new MultipleAsyncSubscribersEvent("Test"));

    [Benchmark(Description = "Publish with multiple sync and async subscribers")]
    public void PublishMultipleSyncAndAsyncSubscribers() => Api.Publish(new MultipleSyncAndAsyncSubscribersEvent("Test"));

    [Benchmark(Description = "PublishAsync with single sync subscriber")]
    public Task PublishAsyncSingleSyncSubscriber() => Api.PublishAsync(new SingleSyncSubscriberEvent("Test"));

    [Benchmark(Description = "PublishAsync with single async subscriber")]
    public Task PublishAsyncSingleAsyncSubscriber() => Api.PublishAsync(new SingleAsyncSubscriberEvent("Test"));

    [Benchmark(Description = "PublishAsync with multiple sync subscribers")]
    public Task PublishAsyncMultipleSyncSubscribers() => Api.PublishAsync(new MultipleSyncSubscribersEvent("Test"));

    [Benchmark(Description = "PublishAsync with multiple async subscribers")]
    public Task PublishAsyncMultipleAsyncSubscribers() => Api.PublishAsync(new MultipleAsyncSubscribersEvent("Test"));

    [Benchmark(Description = "PublishAsync with multiple sync and async subscribers")]
    public Task PublishAsyncMultipleSyncAndAsyncSubscribers() => Api.PublishAsync(new MultipleSyncAndAsyncSubscribersEvent("Test"));

    protected override ScenarioSettings CreateSettings() => new()
    {
        SingletonSubscribers =
        [
            typeof(LoggingSyncSubscriber<SingleSyncSubscriberEvent>),
            typeof(LoggingAsyncSubscriber<SingleAsyncSubscriberEvent>),
            typeof(LoggingSyncSubscriber<MultipleSyncSubscribersEvent>),
            typeof(LoggingSyncSubscriber<MultipleSyncSubscribersEvent>),
            typeof(LoggingSyncSubscriber<MultipleSyncSubscribersEvent>),
            typeof(LoggingAsyncSubscriber<MultipleAsyncSubscribersEvent>),
            typeof(LoggingAsyncSubscriber<MultipleAsyncSubscribersEvent>),
            typeof(LoggingAsyncSubscriber<MultipleAsyncSubscribersEvent>),
            typeof(LoggingSyncSubscriber<MultipleSyncAndAsyncSubscribersEvent>),
            typeof(LoggingAsyncSubscriber<MultipleSyncAndAsyncSubscribersEvent>)
        ]
    };

    private record SingleSyncSubscriberEvent(string Text);

    private record SingleAsyncSubscriberEvent(string Text);

    private record MultipleSyncSubscribersEvent(string Text);

    private record MultipleAsyncSubscribersEvent(string Text);

    private record MultipleSyncAndAsyncSubscribersEvent(string Text);
}
