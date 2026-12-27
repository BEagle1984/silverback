// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public partial class BrokerClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectAsync_ShouldConnectAgain_WhenEarlierDisconnectFailed(bool isDisconnectedMeanwhile)
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));
        client.Status.ShouldBe(ClientStatus.Initialized);

        // The latest request wins
        if (isDisconnectedMeanwhile)
            client.DisconnectCoreHandler = disconnectingClient => disconnectingClient.DisconnectAsync();

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(isDisconnectedMeanwhile ? 1 : 2);
        client.Status.ShouldBe(isDisconnectedMeanwhile ? ClientStatus.Disconnected : ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldThrowAndDisconnectOnlyIfConnectionIsLost_WhenHandlerFails(bool isLost)
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter eventsCounter = new(client);
        int callbackCount = 0;
        client.DisconnectingCallback = () =>
        {
            callbackCount++;
            return ValueTask.CompletedTask;
        };
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        client.IsLost = isLost;

        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        client.Status.ShouldBe(isLost ? ClientStatus.Disconnected : ClientStatus.Initialized);
        callbackCount.ShouldBe(isLost ? 1 : 0);
        client.DisconnectCount.ShouldBe(isLost ? 1 : 0);
        eventsCounter.DisconnectedCount.ShouldBe(isLost ? 1 : 0);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCount.ShouldBe(isLost ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_ShouldThrowAndDisconnectOnlyIfConnectionIsLost_WhenHandlerFails(bool isLost)
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        client.IsLost = isLost;

        await Should.ThrowAsync<NotSupportedException>(client.DisposeAsync().AsTask().WaitAsync(Timeout));

        client.Status.ShouldBe(isLost ? ClientStatus.Disconnected : ClientStatus.Initialized);

        await client.DisposeAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.DisconnectCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldThrowAndDisconnectOnlyIfConnectionIsLost_WhenCallbackFails(bool isLost)
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.IsLost = isLost;
        client.DisconnectingCallback = () => throw new NotSupportedException("Callback failed.");

        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        client.Status.ShouldBe(isLost ? ClientStatus.Disconnected : ClientStatus.Initialized);
        client.DisconnectCount.ShouldBe(isLost ? 1 : 0);
        client.DisconnectingCallback = null;
    }

    [Fact]
    public async Task DisconnectAsync_ShouldThrowBothFailures_WhenHandlerAndCallbackFailAndConnectionIsLost()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        client.IsLost = true;
        client.DisconnectingCallback = () => throw new InvalidOperationException("Callback failed.");

        AggregateException exception = await Should.ThrowAsync<AggregateException>(
            client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        exception.InnerExceptions.Count.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldConnectWithoutWaiting_WhenHandlerFailsAndConnectionIsLost()
    {
        // The clock of the retry delay is frozen
        await using TestBrokerClient client = new(new HookLogger(), new FakeTimeProvider());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        client.IsLost = true;

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(2);
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenHandlerFailsWhileCompletingEarlierDisconnectionAndConnectionIsLost()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 2);
        await Should.ThrowAsync<InvalidOperationException>(client.ConnectAsync().AsTask().WaitAsync(Timeout));
        client.IsDisconnectPending.ShouldBeTrue();
        client.IsLost = true;

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.IsDisconnectPending.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Initialized);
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
