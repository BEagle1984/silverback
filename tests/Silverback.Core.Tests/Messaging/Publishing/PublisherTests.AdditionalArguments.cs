// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Publishing;

public partial class PublisherTests
{
    [Fact]
    public void Publish_ShouldResolveAdditionalArguments()
    {
        Counter counter = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton(counter)
            .AddFakeLogger()
            .AddSilverback()
            .AddTransientSubscriber(_ => new SubscriberWithParameters(CancellationToken.None)));
        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        publisher.Publish(new TestEventOne());

        counter.Value.ShouldBe(2);
    }

    [Fact]
    public async Task PublishAsync_ShouldResolveAdditionalArguments()
    {
        Counter counter = new();
        CancellationToken cancellationToken = new(false);
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton(counter)
            .AddFakeLogger()
            .AddSilverback()
            .AddTransientSubscriber(_ => new SubscriberWithParameters(cancellationToken)));
        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishAsync(new TestEventOne(), cancellationToken);

        counter.Value.ShouldBe(2);
    }

    [Fact]
    public void Publish_ShouldResolveAdditionalDelegateSubscriberArguments()
    {
        Counter counter = new();

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton(counter)
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne, Counter>(Handle1)
            .AddDelegateSubscriber<object, Counter>(Handle2));

        static void Handle1(TestEvent message, Counter counter) => counter.Increment();
        static Task Handle2(object message, Counter counterParam) => counterParam.IncrementAsync();

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        publisher.Publish(new TestEventOne());

        counter.Value.ShouldBe(2);
    }

    [Fact]
    public async Task PublishAsync_ShouldResolveAdditionalDelegateSubscriberArguments()
    {
        Counter counter = new();
        CancellationToken cancellationTokenArgument = new(false);
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton(counter)
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne, Counter>(Handle1)
            .AddDelegateSubscriber<object, Counter, CancellationToken>(Handle2));

        static void Handle1(TestEvent message, Counter counter) => counter.Increment();

        Task Handle2(object message, Counter counterParam, CancellationToken cancellationToken)
        {
            if (cancellationToken != cancellationTokenArgument)
                throw new ArgumentException("The passed cancellationToken doesn't match with the expected one.");

            return counterParam.IncrementAsync();
        }

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishAsync(new TestEventOne(), cancellationTokenArgument);

        counter.Value.ShouldBe(2);
    }

    [Fact]
    public async Task PublishAndPublishAsync_ShouldInvokeDelegateSubscribersWithOneAdditionalArgument()
    {
        Counter counter = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton(counter)
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne, Counter, int>(Handle1)
            .AddDelegateSubscriber<TestEventOne, Counter, int>(Handle2)
            .AddDelegateSubscriber<TestEventOne, Counter>(Handle3)
            .AddDelegateSubscriber<TestEventOne, Counter, int>(Handle4));

        static int Handle1(TestEventOne message, Counter counterParam) => counterParam.Increment();
        static Task<int> Handle2(TestEventOne message, Counter counterParam) => counterParam.IncrementAsync();
        static ValueTask Handle3(TestEventOne message, Counter counterParam) => IncrementAsValueTask(counterParam);
        static ValueTask<int> Handle4(TestEventOne message, Counter counterParam) => ValueTask.FromResult(counterParam.Increment());

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        IReadOnlyCollection<int> syncResults = publisher.Publish<int>(new TestEventOne());
        IReadOnlyCollection<int> asyncResults = await publisher.PublishAsync<int>(new TestEventOne());

        syncResults.Count.ShouldBe(3);
        asyncResults.Count.ShouldBe(3);
        counter.Value.ShouldBe(8);
    }

    [Fact]
    public async Task PublishAndPublishAsync_ShouldInvokeDelegateSubscribersWithTwoAdditionalArguments()
    {
        Counter counter = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton(counter)
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider>(Handle1)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, int>(Handle2)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, int>(Handle3)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider>(Handle4)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, int>(Handle5));

        static void Handle1(TestEventOne message, Counter counterParam, IServiceProvider services) => counterParam.Increment();
        static int Handle2(TestEventOne message, Counter counterParam, IServiceProvider services) => counterParam.Increment();
        static Task<int> Handle3(TestEventOne message, Counter counterParam, IServiceProvider services) => counterParam.IncrementAsync();

        static ValueTask Handle4(TestEventOne message, Counter counterParam, IServiceProvider services) =>
            IncrementAsValueTask(counterParam);

        static ValueTask<int> Handle5(TestEventOne message, Counter counterParam, IServiceProvider services) =>
            ValueTask.FromResult(counterParam.Increment());

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        IReadOnlyCollection<int> syncResults = publisher.Publish<int>(new TestEventOne());
        IReadOnlyCollection<int> asyncResults = await publisher.PublishAsync<int>(new TestEventOne());

        syncResults.Count.ShouldBe(3);
        asyncResults.Count.ShouldBe(3);
        counter.Value.ShouldBe(10);
    }

    [Fact]
    public async Task PublishAndPublishAsync_ShouldInvokeDelegateSubscribersWithThreeAdditionalArguments()
    {
        Counter counter = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddSingleton(counter)
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, CancellationToken>(Handle1)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, CancellationToken, int>(Handle2)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, CancellationToken>(Handle3)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, CancellationToken, int>(Handle4)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, CancellationToken>(Handle5)
            .AddDelegateSubscriber<TestEventOne, Counter, IServiceProvider, CancellationToken, int>(Handle6));

        static void Handle1(TestEventOne message, Counter counterParam, IServiceProvider services, CancellationToken cancellationToken) =>
            counterParam.Increment();

        static int Handle2(TestEventOne message, Counter counterParam, IServiceProvider services, CancellationToken cancellationToken) =>
            counterParam.Increment();

        static Task Handle3(TestEventOne message, Counter counterParam, IServiceProvider services, CancellationToken cancellationToken) =>
            counterParam.IncrementAsync();

        static Task<int> Handle4(
            TestEventOne message,
            Counter counterParam,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
            counterParam.IncrementAsync();

        static ValueTask Handle5(
            TestEventOne message,
            Counter counterParam,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
            IncrementAsValueTask(counterParam);

        static ValueTask<int> Handle6(
            TestEventOne message,
            Counter counterParam,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(counterParam.Increment());

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        IReadOnlyCollection<int> syncResults = publisher.Publish<int>(new TestEventOne());
        IReadOnlyCollection<int> asyncResults = await publisher.PublishAsync<int>(new TestEventOne());

        syncResults.Count.ShouldBe(3);
        asyncResults.Count.ShouldBe(3);
        counter.Value.ShouldBe(12);
    }

    private static ValueTask IncrementAsValueTask(Counter counter)
    {
        counter.Increment();

        return ValueTask.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Test code")]
    private class SubscriberWithParameters
    {
        private readonly CancellationToken _expectedCancellationToken;

        public SubscriberWithParameters(CancellationToken expectedCancellationToken)
        {
            _expectedCancellationToken = expectedCancellationToken;
        }

        [SuppressMessage("ReSharper", "UnusedMember.Local", Justification = "Invoked via reflection")]
        [SuppressMessage("ReSharper", "UnusedParameter.Local", Justification = "Used for routing")]
        [SuppressMessage("ReSharper", "ParameterOnlyUsedForPreconditionCheck.Local", Justification = "Test code")]
        public void SyncSubscriber(TestEventOne message, Counter counter, CancellationToken cancellationToken)
        {
            if (cancellationToken != _expectedCancellationToken)
                throw new ArgumentException("The passed cancellationToken doesn't match with the expected one.");

            counter.Increment();
        }

        [SuppressMessage("ReSharper", "UnusedMember.Local", Justification = "Invoked via reflection")]
        [SuppressMessage("ReSharper", "UnusedParameter.Local", Justification = "Used for routing")]
        [SuppressMessage("ReSharper", "ParameterOnlyUsedForPreconditionCheck.Local", Justification = "Test code")]
        public Task AsyncSubscriber(TestEventOne message, Counter counter, CancellationToken cancellationToken)
        {
            if (cancellationToken != _expectedCancellationToken)
                throw new ArgumentException("The passed cancellationToken doesn't match with the expected one.");

            return counter.IncrementAsync();
        }
    }
}
