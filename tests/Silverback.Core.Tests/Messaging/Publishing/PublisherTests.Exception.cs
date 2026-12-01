// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Subscribers;
using Silverback.Messaging.Subscribers.ArgumentResolvers;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Publishing;

public partial class PublisherTests
{
    [Fact]
    public void Publish_ShouldRethrow_WhenSyncSubscriberThrows()
    {
        TestingCollection<TestEventOne> messages = [];

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne>(Handle1)
            .AddDelegateSubscriber<TestEventOne>(Handle2));

        void Handle1(TestEventOne message) => messages.Add(message);
        static void Handle2(TestEventOne message) => throw new InvalidOperationException("test");

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        Action act = () => publisher.Publish(new TestEventOne());

        act.ShouldThrow<InvalidOperationException>();
        messages.Count.ShouldBe(1);
    }

    [Fact]
    public async Task PublishAsync_ShouldRethrow_WhenSyncSubscriberThrows()
    {
        TestingCollection<TestEventOne> messages = [];

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne>(Handle1)
            .AddDelegateSubscriber<TestEventOne>(Handle2));

        void Handle1(TestEventOne message) => messages.Add(message);
        static void Handle2(TestEventOne message) => throw new InvalidOperationException("test");

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        Func<Task> act = () => publisher.PublishAsync(new TestEventOne());

        await act.ShouldThrowAsync<InvalidOperationException>();
        messages.Count.ShouldBe(1);
    }

    [Fact]
    public void Publish_ShouldRethrow_WhenAsyncSubscriberThrows()
    {
        TestingCollection<TestEventOne> messages = [];

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne>(Handle1)
            .AddDelegateSubscriber<TestEventOne>(Handle2));

        void Handle1(TestEventOne message) => messages.Add(message);
        static Task Handle2(TestEventOne message) => throw new InvalidOperationException("test");

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        Action act1 = () => publisher.Publish(new TestEventOne());
        Action act2 = () => publisher.Publish(new TestEventOne());

        act1.ShouldThrow<InvalidOperationException>();
        act2.ShouldThrow<InvalidOperationException>();
        messages.Count.ShouldBe(2);
    }

    [Fact]
    public async Task PublishAsync_ShouldRethrow_WhenAsyncSubscriberThrows()
    {
        TestingCollection<TestEventOne> messages = [];

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<TestEventOne>(Handle1)
            .AddDelegateSubscriber<TestEventOne>(Handle2));

        void Handle1(TestEventOne message) => messages.Add(message);
        static Task Handle2(TestEventOne message) => throw new InvalidOperationException("test");

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        Func<Task> act1 = () => publisher.PublishAsync(new TestEventOne());
        Func<Task> act2 = () => publisher.PublishAsync(new TestEventOne());

        await act1.ShouldThrowAsync<InvalidOperationException>();
        await act2.ShouldThrowAsync<InvalidOperationException>();
        messages.Count.ShouldBe(2);
    }

    [Fact]
    public async Task PublishAndPublishAsync_ShouldThrow_WhenMessageArgumentResolverIsNeitherSingleNorStream()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .AddDelegateSubscriber<UnsupportedMessageParameter>(Handle)
            .Services
            .AddSingleton<IArgumentResolver, UnsupportedMessageArgumentResolver>());

        static void Handle(UnsupportedMessageParameter message)
        {
            // Never invoked
        }

        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        Action act = () => publisher.Publish(new TestEventOne());
        Func<Task> actAsync = () => publisher.PublishAsync(new TestEventOne());

        act.ShouldThrow<SubscribedMethodInvocationException>().Message.ShouldStartWith(
            "The message argument resolver " +
            "(Silverback.Tests.Core.Messaging.Publishing.PublisherTests+UnsupportedMessageArgumentResolver) " +
            "must implement either ISingleMessageArgumentResolver");
        (await actAsync.ShouldThrowAsync<SubscribedMethodInvocationException>()).Message.ShouldStartWith(
            "The message argument resolver " +
            "(Silverback.Tests.Core.Messaging.Publishing.PublisherTests+UnsupportedMessageArgumentResolver) " +
            "must implement either ISingleMessageArgumentResolver");
    }

    private sealed class UnsupportedMessageParameter;

    private sealed class UnsupportedMessageArgumentResolver : IMessageArgumentResolver
    {
        public bool CanResolve(Type parameterType) => parameterType == typeof(UnsupportedMessageParameter);

        public Type GetMessageType(Type parameterType) => typeof(TestEventOne);
    }
}
