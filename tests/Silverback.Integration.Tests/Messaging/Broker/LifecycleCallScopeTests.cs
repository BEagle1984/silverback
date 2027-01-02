// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public sealed class LifecycleCallScopeTests : IAsyncDisposable
{
    private readonly TestBrokerClient _client = new("client");

    private readonly TestBrokerClient _otherClient = new("other-client");

    [Fact]
    public void Checks_ShouldLetCallsWait_WhenOutsideAnyScope()
    {
        LifecycleCallScope.IsInsideAny.ShouldBeFalse();
        LifecycleCallScope.IsInside(_client).ShouldBeFalse();
        LifecycleCallScope.CanWaitFor(_client, isInTransition: false).ShouldBeTrue();
        LifecycleCallScope.CanWaitFor(_client, isInTransition: true).ShouldBeTrue();
    }

    // Of the other client, only a transition that the call begins itself can be awaited
    [Fact]
    public Task Checks_ShouldNotLetCallsWaitForOwnClient_WhenInsideScopeHoldingItBack()
    {
        LifecycleCallScope scope = new(_client, isHoldingBackClient: true);

        return RunInScopeAsync(scope, () =>
        {
            LifecycleCallScope.IsInsideAny.ShouldBeTrue();
            LifecycleCallScope.IsInside(_client).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_client, isInTransition: false).ShouldBeFalse();
            LifecycleCallScope.CanWaitFor(_client, isInTransition: true).ShouldBeFalse();

            LifecycleCallScope.IsInside(_otherClient).ShouldBeFalse();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: false).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: true).ShouldBeFalse();
        });
    }

    // The scope of the Initialized handlers
    [Fact]
    public Task Checks_ShouldLetCallsWaitForOwnClient_WhenInsideScopeNotHoldingItBack()
    {
        LifecycleCallScope scope = new(_client, isHoldingBackClient: false);

        return RunInScopeAsync(scope, () =>
        {
            LifecycleCallScope.IsInsideAny.ShouldBeTrue();
            LifecycleCallScope.IsInside(_client).ShouldBeFalse();
            LifecycleCallScope.CanWaitFor(_client, isInTransition: false).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_client, isInTransition: true).ShouldBeTrue();

            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: false).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: true).ShouldBeFalse();
        });
    }

    [Fact]
    public Task End_ShouldLetCallsWaitAgain()
    {
        LifecycleCallScope scope = new(_client, isHoldingBackClient: true);

        return RunInScopeAsync(scope, () =>
        {
            scope.End();

            LifecycleCallScope.IsInsideAny.ShouldBeFalse();
            LifecycleCallScope.IsInside(_client).ShouldBeFalse();
            LifecycleCallScope.CanWaitFor(_client, isInTransition: true).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: true).ShouldBeTrue();
        });
    }

    [Fact]
    public Task Checks_ShouldNotLetCallsWait_WhenCalledByProcessing()
    {
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        consumer.Client.Returns(_client);

        return new ChannelIncarnation(consumer).RunAsync(() =>
        {
            LifecycleCallScope.IsInsideAny.ShouldBeTrue();
            LifecycleCallScope.IsInside(_client).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_client, isInTransition: false).ShouldBeFalse();

            LifecycleCallScope.IsInside(_otherClient).ShouldBeFalse();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: false).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: true).ShouldBeFalse();

            return Task.CompletedTask;
        });
    }

    [Fact]
    public void InvokeCallback_ShouldMarkCallbackAndRestorePreviousMark()
    {
        LifecycleCallScope.InvokeCallback(
            _client,
            argument =>
            {
                argument.ShouldBe("argument");
                AssertInsideClientOnly();

                LifecycleCallScope.InvokeCallback(
                    _otherClient,
                    _ =>
                    {
                        LifecycleCallScope.IsInside(_client).ShouldBeFalse();
                        LifecycleCallScope.IsInside(_otherClient).ShouldBeTrue();
                    },
                    0);

                AssertInsideClientOnly();
            },
            "argument");

        LifecycleCallScope.IsInsideAny.ShouldBeFalse();

        void AssertInsideClientOnly()
        {
            LifecycleCallScope.IsInsideAny.ShouldBeTrue();
            LifecycleCallScope.IsInside(_client).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_client, isInTransition: false).ShouldBeFalse();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: false).ShouldBeTrue();
            LifecycleCallScope.CanWaitFor(_otherClient, isInTransition: true).ShouldBeFalse();
        }
    }

    [Fact]
    public void InvokeCallback_ShouldRestorePreviousMark_WhenCallbackThrows()
    {
        Action act = () => LifecycleCallScope.InvokeCallback(_client, _ => throw new InvalidOperationException("Callback failed."), 0);

        act.ShouldThrow<InvalidOperationException>();

        LifecycleCallScope.IsInsideAny.ShouldBeFalse();
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        await _otherClient.DisposeAsync();
    }

    // Like a handler: the scope reaches also the code after an await and the tasks that it starts
    private static async Task RunInScopeAsync(LifecycleCallScope scope, Action assert)
    {
        scope.Enter();
        await Task.Yield();
        await Task.Run(assert);
    }

    private sealed class TestBrokerClient : BrokerClient
    {
        public TestBrokerClient(string name)
            : base(name, TimeProvider.System, Substitute.For<ISilverbackLogger>())
        {
        }

        protected override ValueTask ConnectCoreAsync() => ValueTask.CompletedTask;

        protected override ValueTask DisconnectCoreAsync() => ValueTask.CompletedTask;
    }
}
