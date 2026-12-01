// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using Shouldly;
using Silverback.Messaging.Subscribers;
using Silverback.Messaging.Subscribers.ArgumentResolvers;
using Silverback.Messaging.Subscribers.Subscriptions;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Subscribers.ArgumentResolvers;

public class ArgumentsResolversRepositoryTests
{
    [Fact]
    public void GetMessageArgumentResolver_ShouldReturnResolver()
    {
        SingleMessageArgumentResolver resolver = new();
        ArgumentsResolversRepository repository = new([resolver]);

        (IMessageArgumentResolver messageResolver, Type messageType) = repository.GetMessageArgumentResolver(CreateSubscribedMethod());

        messageResolver.ShouldBeSameAs(resolver);
        messageType.ShouldBe(typeof(TestMessage));
    }

    [Fact]
    public void GetMessageArgumentResolver_ShouldThrow_WhenNoResolverCanResolveMessageParameter()
    {
        ArgumentsResolversRepository repository = new([new DefaultAdditionalArgumentResolver()]);

        Action act = () => repository.GetMessageArgumentResolver(CreateSubscribedMethod());

        act.ShouldThrow<SubscribedMethodInvocationException>().Message.ShouldBe(
            "Cannot invoke the subscribed method 'Handle' in type " +
            "'Silverback.Tests.Core.Messaging.Subscribers.ArgumentResolvers.ArgumentsResolversRepositoryTests+TestSubscriber'. --> " +
            "No resolver could be found for argument 'message' of type " +
            "Silverback.Tests.Core.Messaging.Subscribers.ArgumentResolvers.ArgumentsResolversRepositoryTests+TestMessage. " +
            "Please note that the message (or the enumerable, collection or stream) must always be the first argument of the subscribing " +
            "method.");
    }

    [Fact]
    public void GetAdditionalArgumentsResolvers_ShouldThrow_WhenNoResolverCanResolveAdditionalParameter()
    {
        ArgumentsResolversRepository repository = new([new SingleMessageArgumentResolver()]);

        Action act = () => _ = repository.GetAdditionalArgumentsResolvers(CreateSubscribedMethod()).ToList();

        act.ShouldThrow<SubscribedMethodInvocationException>().Message.ShouldContain("No resolver could be found for argument 'service'");
    }

    private static SubscribedMethod CreateSubscribedMethod() =>
        new(
            _ => new object(),
            typeof(TestSubscriber).GetMethod(nameof(TestSubscriber.Handle), BindingFlags.Public | BindingFlags.Static)!,
            new DelegateSubscriptionOptions());

    private static class TestSubscriber
    {
        [SuppressMessage("ReSharper", "UnusedParameter.Local", Justification = "Only the signature is used")]
        [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Only the signature is used")]
        public static void Handle(TestMessage message, IServiceProvider service)
        {
            // Never invoked: only its signature is used
        }
    }

    private sealed class TestMessage;
}
