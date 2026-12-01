// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers;
using Silverback.Messaging.Subscribers.ArgumentResolvers;
using Silverback.Messaging.Subscribers.Subscriptions;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Subscribers;

public class SubscribedMethodTests
{
    [Fact]
    public void Constructor_ShouldThrow_WhenMethodHasNoParameters()
    {
        MethodInfo methodInfo = GetMethod(nameof(TestSubscriber.HandleWithoutParameters));

        Action act = () => _ = new SubscribedMethod(_ => new object(), methodInfo, new DelegateSubscriptionOptions());

        act.ShouldThrow<SubscribedMethodInvocationException>().Message
            .ShouldEndWith("The subscribed method must have at least 1 argument.");
    }

    [Fact]
    public void MessageArgumentResolver_ShouldThrow_WhenNotInitialized()
    {
        SubscribedMethod subscribedMethod = CreateSubscribedMethod(nameof(TestSubscriber.HandleMessage));

        Action act = () => _ = subscribedMethod.MessageArgumentResolver;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("Not initialized.");
    }

    [Fact]
    public void MessageType_ShouldThrow_WhenNotInitialized()
    {
        SubscribedMethod subscribedMethod = CreateSubscribedMethod(nameof(TestSubscriber.HandleMessage));

        Action act = () => _ = subscribedMethod.MessageType;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("Not initialized.");
    }

    [Fact]
    public void AdditionalArgumentsResolvers_ShouldThrow_WhenNotInitialized()
    {
        SubscribedMethod subscribedMethod = CreateSubscribedMethod(nameof(TestSubscriber.HandleMessage));

        Action act = () => _ = subscribedMethod.AdditionalArgumentsResolvers;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("Not initialized.");
    }

    [Theory]
    [InlineData(nameof(TestSubscriber.HandleMessage), false)]
    [InlineData(nameof(TestSubscriber.HandleEnumerable), true)]
    [InlineData(nameof(TestSubscriber.HandleAsyncEnumerable), false)]
    [InlineData(nameof(TestSubscriber.HandleNonGenericStream), true)]
    public void EnsureInitialized_ShouldSetMayBlockOnStream(string methodName, bool expected)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .Services
            .AddSingleton<IArgumentResolver, NonGenericStreamArgumentResolver>());
        SubscribedMethod subscribedMethod = CreateSubscribedMethod(methodName);

        subscribedMethod.EnsureInitialized(serviceProvider);

        subscribedMethod.MayBlockOnStream.ShouldBe(expected);
    }

    private static MethodInfo GetMethod(string methodName) =>
        typeof(TestSubscriber).GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;

    private static SubscribedMethod CreateSubscribedMethod(string methodName) =>
        new(_ => new object(), GetMethod(methodName), new DelegateSubscriptionOptions());

    [SuppressMessage("ReSharper", "UnusedMember.Local", Justification = "Only the signatures are used")]
    [SuppressMessage("ReSharper", "UnusedParameter.Local", Justification = "Only the signatures are used")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Only the signatures are used")]
    private static class TestSubscriber
    {
        public static void HandleWithoutParameters()
        {
            // Never invoked
        }

        public static void HandleMessage(object message)
        {
            // Never invoked
        }

        public static void HandleEnumerable(IEnumerable<object> messages)
        {
            // Never invoked
        }

        public static void HandleAsyncEnumerable(IAsyncEnumerable<object> messages)
        {
            // Never invoked
        }

        public static void HandleNonGenericStream(NonGenericStream stream)
        {
            // Never invoked
        }
    }

    private sealed class NonGenericStream;

    private sealed class NonGenericStreamArgumentResolver : IStreamEnumerableMessageArgumentResolver
    {
        public bool CanResolve(Type parameterType) => parameterType == typeof(NonGenericStream);

        public Type GetMessageType(Type parameterType) => typeof(object);

        public ILazyArgumentValue GetValue(
            IMessageStreamProvider streamProvider,
            Type targetMessageType,
            IReadOnlyCollection<IMessageFilter>? filters = null) =>
            throw new NotSupportedException();
    }
}
