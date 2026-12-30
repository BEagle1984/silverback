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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler is removed before the disposal")]
    public async Task DisconnectAsync_ShouldThrowAndDisconnectOnlyIfConnectionIsLost_WhenDisconnectCoreFails(bool isLost)
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter eventsCounter = new(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.DisconnectCoreHandler = _ =>
        {
            client.IsLost = isLost;
            throw new NotSupportedException("Disconnect failed.");
        };

        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        client.Status.ShouldBe(isLost ? ClientStatus.Disconnected : ClientStatus.Initialized);
        eventsCounter.DisconnectedCount.ShouldBe(isLost ? 1 : 0);

        client.DisconnectCoreHandler = null;
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCount.ShouldBe(isLost ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The handler must stop failing for the disposal")]
    public async Task DisconnectAsync_ShouldThrowAndDisconnectOnlyIfConnectionIsLost_WhenDisconnectedHandlerFails(bool isLost)
    {
        await using TestBrokerClient client = new(new HookLogger());
        bool isFailing = true;
        client.Disconnected.AddHandler(_ => isFailing
            ? throw new NotSupportedException("Disconnected handler failed.")
            : ValueTask.CompletedTask);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.IsLost = isLost;

        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        client.Status.ShouldBe(isLost ? ClientStatus.Disconnected : ClientStatus.Initialized);
        isFailing = false;
    }

    [Fact]
    public async Task DisconnectAsync_ShouldThrowAllFailures_WhenConnectionIsLost()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        client.IsLost = true;
        client.DisconnectingCallback = () => throw new InvalidOperationException("Callback failed.");
        client.DisconnectCoreHandler = _ => throw new TimeoutException("Disconnect failed.");
        client.Disconnected.AddHandler(_ => throw new FormatException("Disconnected handler failed."));

        AggregateException exception = await Should.ThrowAsync<AggregateException>(
            client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        exception.InnerExceptions.Select(innerException => innerException.GetType()).ShouldBe(
        [
            typeof(NotSupportedException),
            typeof(InvalidOperationException),
            typeof(TimeoutException),
            typeof(FormatException)
        ]);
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
    public async Task ReconnectAsync_ShouldConnectWithoutWaiting_WhenDisconnectCoreFailsAndConnectionIsLost()
    {
        // The clock of the retry delay is frozen
        await using TestBrokerClient client = new(new HookLogger(), new FakeTimeProvider());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.IsLost = true;
        client.DisconnectCoreHandler = failingClient =>
        {
            ((TestBrokerClient)failingClient).DisconnectCoreHandler = null;
            throw new NotSupportedException("Disconnect failed.");
        };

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
