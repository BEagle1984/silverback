// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Mediator;

/// <summary>
///     Measures the cost of publishing a message to one or several sync and async subscribers through the message bus.
/// </summary>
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
            typeof(LoggingSyncSubscriber<SingleSyncSubscriberEvent, First>),
            typeof(LoggingAsyncSubscriber<SingleAsyncSubscriberEvent, First>),
            typeof(LoggingSyncSubscriber<MultipleSyncSubscribersEvent, First>),
            typeof(LoggingSyncSubscriber<MultipleSyncSubscribersEvent, Second>),
            typeof(LoggingSyncSubscriber<MultipleSyncSubscribersEvent, Third>),
            typeof(LoggingAsyncSubscriber<MultipleAsyncSubscribersEvent, First>),
            typeof(LoggingAsyncSubscriber<MultipleAsyncSubscribersEvent, Second>),
            typeof(LoggingAsyncSubscriber<MultipleAsyncSubscribersEvent, Third>),
            typeof(LoggingSyncSubscriber<MultipleSyncAndAsyncSubscribersEvent, First>),
            typeof(LoggingAsyncSubscriber<MultipleSyncAndAsyncSubscribersEvent, First>)
        ]
    };

    protected override IReadOnlyCollection<object> CreateMessages() =>
    [
        new SingleSyncSubscriberEvent("Test"),
        new SingleAsyncSubscriberEvent("Test"),
        new MultipleSyncSubscribersEvent("Test"),
        new MultipleAsyncSubscribersEvent("Test"),
        new MultipleSyncAndAsyncSubscribersEvent("Test")
    ];

    private record SingleSyncSubscriberEvent(string Text);

    private record SingleAsyncSubscriberEvent(string Text);

    private record MultipleSyncSubscribersEvent(string Text);

    private record MultipleAsyncSubscribersEvent(string Text);

    private record MultipleSyncAndAsyncSubscribersEvent(string Text);

    private sealed class First;

    private sealed class Second;

    private sealed class Third;
}
