// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public partial class BrokerClientTests
{
    [Fact]
    public async Task ReconnectAsync_ShouldDoNothing_WhenEarlierDisconnectFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData("disconnecting", false)]
    [InlineData("disconnecting", true)]
    [InlineData("callback", false)]
    [InlineData("callback", true)]
    [InlineData("core", false)]
    [InlineData("core", true)]
    [InlineData("disconnected", false)]
    [InlineData("disconnected", true)]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified on purpose, between the calls")]
    public async Task DisconnectAsync_ShouldThrowFailureAndDisconnect_WhenAnyStepFails(string failingStep, bool isAsync)
    {
        await using TestBrokerClient client = new(new HookLogger());
        bool isFailing = true;

        ValueTask FailIf(string step)
        {
            if (!isFailing || step != failingStep)
                return ValueTask.CompletedTask;

            NotSupportedException exception = new("Step failed.");

            return isAsync ? ValueTask.FromException(exception) : throw exception;
        }

        // The other handlers and steps are executed nevertheless
        client.Disconnecting.AddHandler(_ => FailIf("disconnecting"));
        client.DisconnectingCallback = () => FailIf("callback");
        client.DisconnectCoreHandler = _ => FailIf("core");
        client.Disconnected.AddHandler(_ => FailIf("disconnected"));
        ClientEventsCounter events = new(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        client.Status.ShouldBe(ClientStatus.Disconnected);
        events.DisconnectingCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        events.DisconnectedCount.ShouldBe(1);

        isFailing = false;
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotTakeApartAggregateException_WhenThrownByHandler()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AggregateException thrownException = new(new NotSupportedException(), new FormatException());
        client.Disconnecting.AddHandler(_ => throw thrownException);

        Exception exception = await Should.ThrowAsync<AggregateException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        exception.ShouldBeSameAs(thrownException);
    }

    [Fact]
    public async Task DisposeAsync_ShouldDisconnectWithoutThrowing_WhenAllStepsFail()
    {
        TestBrokerClient client = new(new HookLogger());
        client.Disconnecting.AddHandler(_ => throw new NotSupportedException("Disconnecting handler failed."));
        client.DisconnectingCallback = () => throw new InvalidOperationException("Callback failed.");
        client.DisconnectCoreHandler = _ => throw new TimeoutException("Disconnect failed.");
        client.Disconnected.AddHandler(_ => throw new FormatException("Disconnected handler failed."));
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        await client.DisposeAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.DisconnectCount.ShouldBe(1);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldThrowAllFailuresInFlatAggregateException()
    {
        await using TestBrokerClient client = new(new HookLogger());
        client.Disconnecting.AddHandler(_ => throw new NotSupportedException("First Disconnecting handler failed."));
        client.Disconnecting.AddHandler(_ => ValueTask.FromException(new ArithmeticException("Second Disconnecting handler failed.")));
        client.DisconnectingCallback = () => throw new InvalidOperationException("Callback failed.");
        client.DisconnectCoreHandler = _ => throw new TimeoutException("Disconnect failed.");
        client.Disconnected.AddHandler(_ => throw new FormatException("Disconnected handler failed."));
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        AggregateException exception = await Should.ThrowAsync<AggregateException>(
            client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        exception.InnerExceptions.Select(innerException => innerException.GetType()).ShouldBe(
        [
            typeof(NotSupportedException),
            typeof(ArithmeticException),
            typeof(InvalidOperationException),
            typeof(TimeoutException),
            typeof(FormatException)
        ]);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldConnectAtOnceWithoutThrowing_WhenAllDisconnectStepsFail()
    {
        // The clock of the retry delay is frozen
        await using TestBrokerClient client = new(new HookLogger(), new FakeTimeProvider());
        client.Disconnecting.AddHandler(_ => throw new NotSupportedException("Disconnecting handler failed."));
        client.DisconnectingCallback = () => throw new InvalidOperationException("Callback failed.");
        client.DisconnectCoreHandler = _ => throw new TimeoutException("Disconnect failed.");
        client.Disconnected.AddHandler(_ => throw new FormatException("Disconnected handler failed."));
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(2);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task IsDisconnectOngoing_ShouldBeTrue_WhileDisconnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        bool? isOngoing = null;
        client.DisconnectCoreHandler = _ =>
        {
            isOngoing = client.IsDisconnectOngoing;
            return ValueTask.CompletedTask;
        };

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.IsDisconnectOngoing.ShouldBeFalse();
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        isOngoing.ShouldBe(true);
    }

    [Fact]
    public async Task IsDisconnectOngoing_ShouldBeFalse_WhenDisconnectFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);

        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        client.IsDisconnectOngoing.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsDisconnectOngoing_ShouldBeTrue_WhileRequestOfConsumerIsPending(bool isReconnect)
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.ConsumerState.PendingRequest = isReconnect
            ? ConsumerLifecycleState.Request.Reconnect
            : ConsumerLifecycleState.Request.Stop;
        client.IsDisconnectOngoing.ShouldBeTrue();

        client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.None;
        client.IsDisconnectOngoing.ShouldBeFalse();
    }
}
