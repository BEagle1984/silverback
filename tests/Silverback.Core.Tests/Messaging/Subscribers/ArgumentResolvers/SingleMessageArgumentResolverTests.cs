// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Subscribers.ArgumentResolvers;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Subscribers.ArgumentResolvers;

public class SingleMessageArgumentResolverTests
{
    [Fact]
    public void SkipInvocationIfNull_ShouldReturnFalse()
    {
        SingleMessageArgumentResolver resolver = new();

        resolver.SkipInvocationIfNull.ShouldBeFalse();
    }

    [Fact]
    public void CanResolve_ShouldReturnTrue()
    {
        SingleMessageArgumentResolver resolver = new();

        resolver.CanResolve(typeof(string)).ShouldBeTrue();
    }

    [Fact]
    public void GetMessageType_ShouldReturnParameterType()
    {
        SingleMessageArgumentResolver resolver = new();

        resolver.GetMessageType(typeof(string)).ShouldBe(typeof(string));
    }

    [Fact]
    public void GetValue_ShouldReturnMessage()
    {
        SingleMessageArgumentResolver resolver = new();
        object message = new();

        resolver.GetValue(message, typeof(object)).ShouldBeSameAs(message);
    }
}
