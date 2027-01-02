// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public partial class MqttClientWrapperTests
{
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task ConnectionLost_ShouldConnectAgainWithoutWaitingForDisconnectedHandlers()
    {
        await using NotificationsHarness notifications = new();
        Gate disconnectedGate = notifications.HoldDisconnected();
        ProducerHarness harness = notifications.Producer;
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();
        await WaitUntilAsync(() => notifications.Count("connected") == 1);

        await LoseConnectionAndConnectAgainAsync(harness);

        await disconnectedGate.WaitUntilEnteredAsync();
        await harness.ProduceAsync(1).WaitAsync(Timeout);

        // The connected callback follows the handlers, for the application to be notified in order
        notifications.Events.ShouldBe(["connected", "disconnected"]);
        disconnectedGate.Open();
        await WaitUntilAsync(() => notifications.Count("connected") == 2);
        notifications.Events.ShouldBe(["connected", "disconnected", "connected"]);
    }

    [Fact]
    public async Task ConnectionLost_ShouldInvokeDisconnectedHandlersOnceMore_WhenLostRepeatedlyWhileTheyAreRunning()
    {
        await using NotificationsHarness notifications = new();
        Gate disconnectedGate = notifications.HoldDisconnected();
        ProducerHarness harness = notifications.Producer;
        await harness.ConnectAsync();
        await WaitUntilAsync(() => notifications.Count("connected") == 1);

        for (int i = 0; i < 4; i++)
        {
            await LoseConnectionAndConnectAgainAsync(harness);
        }

        notifications.Count("disconnected").ShouldBe(1);
        disconnectedGate.Open();
        await WaitUntilAsync(() => notifications.Count("connected") == 2);
        await Task.Delay(SettleDelay);

        notifications.Events.ShouldBe(["connected", "disconnected", "disconnected", "connected"]);

        // The following losses are notified as usual
        await LoseConnectionAndConnectAgainAsync(harness);
        await WaitUntilAsync(() => notifications.Count("connected") == 3);
        notifications.Count("disconnected").ShouldBe(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLost_ShouldDropWaitingNotification_WhenClientIsDisconnected(bool isReconnecting)
    {
        await using NotificationsHarness notifications = new();
        Gate disconnectedGate = notifications.HoldDisconnected();
        ProducerHarness harness = notifications.Producer;
        await harness.ConnectAsync();
        await WaitUntilAsync(() => notifications.Count("connected") == 1);
        await LoseConnectionAndConnectAgainAsync(harness);
        await LoseConnectionAndConnectAgainAsync(harness);

        if (isReconnecting)
            await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        else
            await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        // The one of the running handlers and the one of the requested disconnection
        notifications.Count("disconnected").ShouldBe(2);
        disconnectedGate.Open();
        await WaitUntilAsync(() => notifications.Count("connected") == (isReconnecting ? 2 : 1));
        await Task.Delay(SettleDelay);

        notifications.Count("disconnected").ShouldBe(2);
        notifications.Count("connected").ShouldBe(isReconnecting ? 2 : 1);
    }

    [Fact]
    public async Task ConnectionLost_ShouldDropWaitingNotification_WhenClientIsDisconnecting()
    {
        await using NotificationsHarness notifications = new();
        Gate disconnectedGate = notifications.HoldDisconnected();
        ProducerHarness harness = notifications.Producer;
        Gate disconnectingGate = new();
        harness.Client.Disconnecting.AddHandler(_ => disconnectingGate.PassAsync());
        await harness.ConnectAsync();
        await WaitUntilAsync(() => notifications.Count("connected") == 1);
        await LoseConnectionAndConnectAgainAsync(harness);
        await LoseConnectionAndConnectAgainAsync(harness);
        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await disconnectingGate.WaitUntilEnteredAsync();

        disconnectedGate.Open();
        await Task.Delay(SettleDelay);

        // Neither the handlers for the last loss, nor the callback for the last connection
        notifications.Events.ShouldBe(["connected", "disconnected"]);
        disconnectingGate.Open();
        await disconnecting.WaitAsync(Timeout);
        notifications.Events.ShouldBe(["connected", "disconnected", "disconnected"]);
    }

    [Fact]
    public async Task ConnectionLost_ShouldLogFailuresOfDisconnectedHandlersAndNotInvokeThemAgain()
    {
        await using ProducerHarness harness = new();
        int disconnectedCount = 0;
        int connectionLostCount = 0;
        harness.Client.Disconnected.AddHandler(_ => Interlocked.Increment(ref disconnectedCount) == 1
            ? throw new NotSupportedException("First handler failed.")
            : ValueTask.CompletedTask);
        harness.Client.Disconnected.AddHandler(_ => disconnectedCount == 1
            ? ValueTask.FromException(new FormatException("Second handler failed."))
            : ValueTask.CompletedTask);

        // The cleanup is repeated until it succeeds, but not the notification
        harness.Client.ConnectionLost.AddHandler(_ => Interlocked.Increment(ref connectionLostCount) == 1
            ? throw new InvalidOperationException("Cleanup failed.")
            : ValueTask.CompletedTask);
        await harness.ConnectAsync();
        harness.LoseConnection();
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => connectionLostCount == 1);
        harness.ConnectionAttempts.ShouldBe(1);

        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => harness.ConnectionAttempts == 2);

        harness.Logger.Received(LogLevel.Warning, typeof(NotSupportedException), eventId: MqttLogEvents.ConnectError.EventId.Id, expectedCount: 1);
        harness.Logger.Received(LogLevel.Warning, typeof(FormatException), eventId: MqttLogEvents.ConnectError.EventId.Id, expectedCount: 1);
        connectionLostCount.ShouldBe(2);
        disconnectedCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectionLost_ShouldInvokeDisconnectedHandlers_WhenConnectedCallbackIsRunning()
    {
        await using NotificationsHarness notifications = new();
        Gate connectedGate = notifications.HoldConnected();
        ProducerHarness harness = notifications.Producer;
        await harness.ConnectAsync();
        await connectedGate.WaitUntilEnteredAsync();

        harness.LoseConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        await WaitUntilAsync(() => notifications.Count("disconnected") == 1);
        connectedGate.Open();
    }

    // Otherwise the application would consider the client connected until the connection is established again
    [Fact]
    public async Task ConnectionLost_ShouldSkipWaitingConnectedCallback_WhenConnectionIsLostAgain()
    {
        await using NotificationsHarness notifications = new();
        Gate disconnectedGate = notifications.HoldDisconnected();
        ProducerHarness harness = notifications.Producer;
        await harness.ConnectAsync();
        await WaitUntilAsync(() => notifications.Count("connected") == 1);
        await LoseConnectionAndConnectAgainAsync(harness);
        int attemptsCount = harness.ConnectionAttempts;
        harness.LoseConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => harness.ConnectionAttempts > attemptsCount);

        disconnectedGate.Open();
        await WaitUntilAsync(() => notifications.Count("disconnected") == 2);
        await Task.Delay(SettleDelay);

        notifications.Events.ShouldBe(["connected", "disconnected", "disconnected"]);
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => notifications.Count("connected") == 2);
        notifications.Events.ShouldBe(["connected", "disconnected", "disconnected", "connected"]);
    }

    [Theory]
    [InlineData("disconnect", 0)]
    [InlineData("reconnect", 1)]
    [InlineData("lost-connection", 0)]
    public async Task ConnectedCallbacks_ShouldBeSkipped_WhenConnectionEndsBeforeTheyBegin(string ending, int expectedOtherCallbacks)
    {
        await using NotificationsHarness notifications = new();
        Gate connectedGate = notifications.HoldConnected();
        ProducerHarness harness = notifications.Producer;
        await harness.ConnectAsync();
        await connectedGate.WaitUntilEnteredAsync();

        if (ending == "disconnect")
            await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        else if (ending == "reconnect")
            await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        else
            await LoseConnectionAsync(harness);

        // The new connection invokes all of them
        await WaitUntilAsync(() => notifications.Count("disconnected") == 1 && notifications.OtherCallbacksCount == expectedOtherCallbacks);
        connectedGate.Open();
        await Task.Delay(SettleDelay);

        notifications.OtherCallbacksCount.ShouldBe(expectedOtherCallbacks);
    }

    [Fact]
    public async Task ConnectedCallbacks_ShouldBeSkippedUntilNextConnection_WhenLossIsNotNoticedYet()
    {
        await using NotificationsHarness notifications = new();
        Gate connectedGate = notifications.HoldConnected();
        ProducerHarness harness = notifications.Producer;
        await harness.ConnectAsync();
        await connectedGate.WaitUntilEnteredAsync();

        harness.LoseConnection();
        connectedGate.Open();
        await Task.Delay(SettleDelay);

        notifications.Count("disconnected").ShouldBe(0);
        notifications.OtherCallbacksCount.ShouldBe(0);

        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => notifications.OtherCallbacksCount == 1);
        notifications.Events.ShouldBe(["connected", "disconnected", "connected"]);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldSkipConnectedCallback_WhenClientConnectsForTheFirstTimeMeanwhile()
    {
        await using NotificationsHarness notifications = new();
        ProducerHarness harness = notifications.Producer;
        Gate disconnectingGate = new();
        TaskCompletionSource subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnecting.AddHandler(_ => disconnectingGate.PassAsync());
        harness.Client.Subscribed.AddHandler(_ =>
        {
            subscribed.SetResult();

            return ValueTask.CompletedTask;
        });
        await StartConnectionAttemptAsync(harness, isConnectionLost: false);
        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await disconnectingGate.WaitUntilEnteredAsync();

        harness.ReleaseConnection();
        await subscribed.Task.WaitAsync(Timeout);
        await Task.Delay(SettleDelay);
        disconnectingGate.Open();
        await disconnecting.WaitAsync(Timeout);

        notifications.Events.ShouldBe(["disconnected"]);
    }

    // The connection loop can't connect again before the handler returns
    [Theory]
    [InlineData("Connected")]
    [InlineData("Subscribed")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task Produce_ShouldFail_WhenConnectionIsLostAndHandlerWaitsForIt(string eventName)
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GetEvent(harness.Client, eventName).AddHandler(async _ =>
        {
            if (failure.Task.IsCompleted)
                return;

            harness.LoseConnection();
            harness.RestoreConnection();
            failure.SetResult(await Should.ThrowAsync<Exception>(() => harness.ProduceAsync(1).WaitAsync(Timeout)));
        });
        await harness.Client.ConnectAsync();

        (await failure.Task.WaitAsync(Timeout)).ShouldBeOfType<ProduceException>();

        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => harness.ConnectionAttempts == 2 && harness.Client.IsConnected);
        await harness.ProduceAsync(2).WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([2]);
    }

    [Fact]
    public async Task Produce_ShouldWaitForConnection_WhenCalledByConnectedCallback()
    {
        await using NotificationsHarness notifications = new();
        ProducerHarness harness = notifications.Producer;
        harness.ReleasePublish.TrySetResult(true);
        Gate connectedGate = notifications.HoldConnected();
        await harness.ConnectAsync();
        await connectedGate.WaitUntilEnteredAsync();

        harness.LoseConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => harness.ConnectionAttempts == 2);
        Task publishing = harness.ProduceAsync(1);
        await Task.Delay(SettleDelay);
        publishing.IsCompleted.ShouldBeFalse();

        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await publishing.WaitAsync(Timeout);
        connectedGate.Open();
    }

    // The setup of a connection must neither outlive the disconnection nor overlap the one of the next connection
    [Theory]
    [InlineData("Connected")]
    [InlineData("Subscribed")]
    public async Task DisconnectAsync_ShouldWaitForHandlersOfConnectionLoop(string eventName)
    {
        await using ProducerHarness harness = new();
        ConcurrentQueue<string> events = new();
        Gate handlerGate = new();
        GetEvent(harness.Client, eventName).AddHandler(async _ =>
        {
            events.Enqueue("begin");
            await handlerGate.PassAsync();
            events.Enqueue("end");
        });
        harness.Client.Disconnected.AddHandler(_ =>
        {
            events.Enqueue("disconnected");

            return ValueTask.CompletedTask;
        });
        int subscribedCount = 0;
        harness.Client.Subscribed.AddHandler(_ =>
        {
            Interlocked.Increment(ref subscribedCount);

            return ValueTask.CompletedTask;
        });
        await harness.Client.ConnectAsync();
        await handlerGate.WaitUntilEnteredAsync();

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        Task connecting = harness.Client.ConnectAsync().AsTask();
        await Task.Delay(SettleDelay);
        disconnecting.IsCompleted.ShouldBeFalse();
        connecting.IsCompleted.ShouldBeFalse();
        handlerGate.Open();
        await Task.WhenAll(disconnecting, connecting).WaitAsync(Timeout);
        await WaitUntilAsync(() => events.Count == 5);

        events.ShouldBe(["begin", "end", "disconnected", "begin", "end"]);

        // The setup of the first connection ends with the canceled step
        await WaitUntilAsync(() => subscribedCount == (eventName == "Connected" ? 1 : 2));
    }

    [Theory]
    [InlineData("Connected", "connect")]
    [InlineData("Connected", "disconnect")]
    [InlineData("Connected", "reconnect")]
    [InlineData("Connected", "dispose")]
    [InlineData("Subscribed", "connect")]
    [InlineData("Subscribed", "disconnect")]
    [InlineData("Subscribed", "reconnect")]
    [InlineData("Subscribed", "dispose")]
    [InlineData("ConnectionLost", "connect")]
    [InlineData("ConnectionLost", "disconnect")]
    [InlineData("ConnectionLost", "reconnect")]
    [InlineData("ConnectionLost", "dispose")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task LifecycleCalls_ShouldNotWait_WhenCalledByHandlerOfConnectionLoop(string eventName, string call)
    {
        await using ProducerHarness harness = new();
        TaskCompletionSource handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask HandleAsync()
        {
            if (handled.Task.IsCompleted)
                return;

            await (call switch
            {
                "connect" => harness.Client.ConnectAsync(),
                "disconnect" => harness.Client.DisconnectAsync(),
                "reconnect" => harness.Client.ReconnectAsync(),
                _ => harness.Client.DisposeAsync()
            });
            handled.TrySetResult();
        }

        if (eventName == "ConnectionLost")
            harness.Client.ConnectionLost.AddHandler(_ => HandleAsync());
        else
            GetEvent(harness.Client, eventName).AddHandler(_ => HandleAsync());

        await harness.Client.ConnectAsync();

        if (eventName == "ConnectionLost")
        {
            await WaitUntilAsync(() => harness.Client.IsConnected);
            harness.LoseConnection();
            harness.RestoreConnection();
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        }

        await handled.Task.WaitAsync(Timeout);
        bool isConnectedAtTheEnd = call is "connect" or "reconnect";
        await WaitUntilAsync(() =>
            harness.Client.Status == (isConnectedAtTheEnd ? ClientStatus.Initialized : ClientStatus.Disconnected) &&
            harness.Client.IsConnected == isConnectedAtTheEnd);
    }

    // The disconnection waits for the messages being published, and so for their callbacks
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "The callbacks are synchronous")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks complete before the harness is disposed")]
    public async Task DisconnectAsync_ShouldNotWaitForItself_WhenCalledByProduceCallback(bool isFailing)
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        harness.FailFirstPublish = isFailing;
        await harness.ConnectAsync();
        TaskCompletionSource<bool> returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Disconnect() => returned.SetResult(harness.Client.DisconnectAsync().AsTask().Wait(Timeout));

        harness.Produce(1, _ => Disconnect(), _ => Disconnect());

        (await returned.Task.WaitAsync(Timeout * 2)).ShouldBeTrue();
        await WaitUntilAsync(() => harness.Client.Status == ClientStatus.Disconnected);
    }

    private static AsyncEvent<BrokerClient> GetEvent(MqttClientWrapper client, string eventName) =>
        eventName == "Connected" ? client.Connected : client.Subscribed;

    private static async Task LoseConnectionAsync(ProducerHarness harness)
    {
        harness.LoseConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
    }

    // Returns once the connection loop handled the loss and the client is connected again
    private static async Task LoseConnectionAndConnectAgainAsync(ProducerHarness harness)
    {
        int attemptsCount = harness.ConnectionAttempts;
        harness.LoseConnection();
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => harness.ConnectionAttempts > attemptsCount && harness.Client.IsConnected);
    }

    // Records how the application is notified of the state of the connection
    private sealed class NotificationsHarness : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _events = new();

        private Gate? _connectedGate;

        private Gate? _disconnectedGate;

        private int _otherCallbacksCount;

        [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
        public NotificationsHarness()
        {
            IMqttClientConnectedCallback connectedCallback = Substitute.For<IMqttClientConnectedCallback>();
            connectedCallback.OnClientConnectedAsync(Arg.Any<MqttClientConnectedCallbackContext>()).Returns(_ =>
            {
                _events.Enqueue("connected");

                return Interlocked.Exchange(ref _connectedGate, null)?.PassAsync().AsTask() ?? Task.CompletedTask;
            });

            IMqttClientConnectedCallback otherConnectedCallback = Substitute.For<IMqttClientConnectedCallback>();
            otherConnectedCallback.OnClientConnectedAsync(Arg.Any<MqttClientConnectedCallbackContext>()).Returns(_ =>
            {
                Interlocked.Increment(ref _otherCallbacksCount);

                return Task.CompletedTask;
            });

            IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
            callbacksInvoker
                .InvokeAsync(Arg.Any<Func<IMqttClientConnectedCallback, Task>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>())
                .Returns(call => InvokeCallbacksAsync(call.Arg<Func<IMqttClientConnectedCallback, Task>>()));
            Producer = new ProducerHarness(callbacksInvoker: callbacksInvoker);
            Producer.Client.Disconnected.AddHandler(_ =>
            {
                _events.Enqueue("disconnected");

                return Interlocked.Exchange(ref _disconnectedGate, null)?.PassAsync() ?? ValueTask.CompletedTask;
            });

            async ValueTask InvokeCallbacksAsync(Func<IMqttClientConnectedCallback, Task> action)
            {
                await action.Invoke(connectedCallback);
                await action.Invoke(otherConnectedCallback);
            }
        }

        public ProducerHarness Producer { get; }

        public string[] Events => [.. _events];

        // The connected callback that is invoked after the recorded one returned
        public int OtherCallbacksCount => _otherCallbacksCount;

        public int Count(string eventName) => _events.Count(recordedEvent => recordedEvent == eventName);

        // Holds back the next callback
        public Gate HoldConnected() => _connectedGate = new Gate();

        // Holds back the next handler
        public Gate HoldDisconnected() => _disconnectedGate = new Gate();

        public ValueTask DisposeAsync() => Producer.DisposeAsync();
    }

    // Holds back the code that passes through it, until it's opened. Not forever, for a failed assertion not to hang the disposal.
    private sealed class Gate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilEnteredAsync() => _entered.Task.WaitAsync(Timeout);

        public void Open() => _opened.TrySetResult();

        public ValueTask PassAsync()
        {
            _entered.TrySetResult();

            return new ValueTask(_opened.Task.WaitAsync(Timeout));
        }
    }
}
