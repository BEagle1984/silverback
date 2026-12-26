// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Subscribers;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Publishing;

public class SubscriberInvocationResultsTests
{
    [Fact]
    public void AnyInvoked_ShouldReturnTrue_WhenAtLeastOneSubscriberWasInvoked()
    {
        new SubscriberInvocationResults(MethodInvocationResult.Invoked, null).AnyInvoked().ShouldBeTrue();
        new SubscriberInvocationResults(null, [MethodInvocationResult.NotInvoked, MethodInvocationResult.Invoked])
            .AnyInvoked().ShouldBeTrue();
    }

    [Fact]
    public void AnyInvoked_ShouldReturnFalse_WhenNoSubscriberWasInvoked()
    {
        default(SubscriberInvocationResults).AnyInvoked().ShouldBeFalse();
        new SubscriberInvocationResults(MethodInvocationResult.NotInvoked, null).AnyInvoked().ShouldBeFalse();
        new SubscriberInvocationResults(null, [MethodInvocationResult.NotInvoked]).AnyInvoked().ShouldBeFalse();
    }
}
