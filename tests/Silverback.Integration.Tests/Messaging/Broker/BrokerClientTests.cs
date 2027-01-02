// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public partial class BrokerClientTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ConnectAsync_ShouldConnectOnceAndLetAllCallersWait_WhenCalledConcurrently()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        Gate connectGate = new();
        client.ConnectCoreHandler = _ => connectGate.PassAsync();

        Task firstConnectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task secondConnectTask = client.ConnectAsync().AsTask();

        client.Status.ShouldBe(ClientStatus.Initializing);
        secondConnectTask.IsCompleted.ShouldBeFalse();

        connectGate.Open();
        await Task.WhenAll(firstConnectTask, secondConnectTask).WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(1);
        events.InitializedCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldInvokeHandlersWithoutContextOfCaller()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AsyncLocal<string?> asyncLocal = new() { Value = "caller" };
        using Activity activity = new("caller");
        activity.Start();
        List<string?> values = [];
        List<Activity?> activities = [];

        ValueTask CaptureContext(BrokerClient brokerClient)
        {
            values.Add(asyncLocal.Value);
            activities.Add(Activity.Current);
            return ValueTask.CompletedTask;
        }

        client.Initializing.AddHandler(CaptureContext);
        client.Initialized.AddHandler(CaptureContext);
        client.Disconnecting.AddHandler(CaptureContext);
        client.Disconnected.AddHandler(CaptureContext);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        values.ShouldBe([null, null, null, null]);
        activities.ShouldBe([null, null, null, null]);
    }

    // The callers can block all the threads of the pool, e.g. while creating the transactional producers
    [Fact]
    public async Task ConnectAsyncAndDisconnectAsync_ShouldNotDependOnThreadPool()
    {
        await using TestBrokerClient client = new(new HookLogger());
        List<bool> isThreadPoolThread = [];

        ValueTask CaptureThread(BrokerClient brokerClient)
        {
            isThreadPoolThread.Add(Thread.CurrentThread.IsThreadPoolThread);
            return ValueTask.CompletedTask;
        }

        client.Initializing.AddHandler(CaptureThread);
        client.Initialized.AddHandler(CaptureThread);
        client.Disconnecting.AddHandler(CaptureThread);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        isThreadPoolThread.ShouldBe([false, false, false]);
    }

    [Fact]
    public async Task ConnectAsync_ShouldSetInitializedStatusBeforeInvokingInitializedHandlers()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientStatus? statusInHandler = null;
        client.Initialized.AddHandler(brokerClient =>
        {
            statusInHandler = brokerClient.Status;
            return ValueTask.CompletedTask;
        });

        await client.ConnectAsync();

        statusInHandler.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldResetStatus_WhenInitializingHandlerFails()
    {
        await using TestBrokerClient client = new(new HookLogger());
        client.Initializing.AddHandler(_ => throw new InvalidOperationException("Test"));

        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        client.ConnectCount.ShouldBe(0);
        client.DisconnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnect_WhenInitializedHandlerFails()
    {
        await using TestBrokerClient client = new(new HookLogger());
        int disconnectingCount = 0;
        client.Initialized.AddHandler(_ => throw new InvalidOperationException("Test"));
        client.Disconnecting.AddHandler(_ =>
        {
            Interlocked.Increment(ref disconnectingCount);
            return ValueTask.CompletedTask;
        });

        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        disconnectingCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldBeAbleToConnectAgain_WhenInitializedHandlerFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        int initializedCount = 0;
        client.Initialized.AddHandler(_ =>
        {
            if (Interlocked.Increment(ref initializedCount) == 1)
                throw new InvalidOperationException("Test");

            return ValueTask.CompletedTask;
        });

        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());
        await client.ConnectAsync();

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrowOnlyHandlerExceptionAndDisconnect_WhenInitializedAndDisconnectingHandlersFail()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            client.ConnectAsync().AsTask().WaitAsync(Timeout));

        exception.Message.ShouldBe("Initialized handler failed.");
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnectOnlyFailedConnection_WhenCalledDuringItsCleanup()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 0);
        Gate cleanupGate = new();
        client.Disconnecting.AddHandler(_ => cleanupGate.PassAsync());

        Task failingConnectTask = client.ConnectAsync().AsTask();
        await cleanupGate.WaitUntilEnteredAsync();
        Task[] connectTasks = [client.ConnectAsync().AsTask(), client.ConnectAsync().AsTask()];
        cleanupGate.Open();

        await Should.ThrowAsync<InvalidOperationException>(failingConnectTask.WaitAsync(Timeout));
        await Task.WhenAll(connectTasks).WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnectOnceDisconnected_WhenCalledWhileDisconnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        Gate disconnectGate = new();
        client.DisconnectCoreHandler = _ => disconnectGate.PassAsync();

        Task disconnectTask = client.DisconnectAsync().AsTask();
        await disconnectGate.WaitUntilEnteredAsync();
        Task[] connectTasks = [client.ConnectAsync().AsTask(), client.ConnectAsync().AsTask()];

        client.Status.ShouldBe(ClientStatus.Disconnecting);
        connectTasks.ShouldAllBe(connectTask => !connectTask.IsCompleted);

        disconnectGate.Open();
        await disconnectTask.WaitAsync(Timeout);
        await Task.WhenAll(connectTasks).WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        events.InitializedCount.ShouldBe(2);
        events.DisconnectedCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectAsync_ShouldReturnWithoutConnecting_WhenDisconnectIsRequestedAgainWhileDisconnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        Gate disconnectGate = new();
        client.DisconnectCoreHandler = _ => disconnectGate.PassAsync();

        Task disconnectTask = client.DisconnectAsync().AsTask();
        await disconnectGate.WaitUntilEnteredAsync();
        Task connectTask = client.ConnectAsync().AsTask();
        Task secondDisconnectTask = client.DisconnectAsync().AsTask();

        await connectTask.WaitAsync(Timeout);
        secondDisconnectTask.IsCompleted.ShouldBeFalse();

        disconnectGate.Open();
        await Task.WhenAll(disconnectTask, secondDisconnectTask).WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldConnectAfterPendingStop(bool isDisconnectRequestedAfterward)
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.Stop;
        client.ConsumerState.IsKeptStopped = true;

        Task connectTask = client.ConnectAsync().AsTask();
        client.ConsumerState.IsKeptStopped.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Initialized);
        connectTask.IsCompleted.ShouldBeFalse();

        if (isDisconnectRequestedAfterward)
        {
            await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        }
        else
        {
            client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.None;
            await client.TryBeginDisconnect(false).ShouldNotBeNull().Invoke().WaitAsync(Timeout);
        }

        await connectTask.WaitAsync(Timeout);
        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(isDisconnectRequestedAfterward ? 1 : 2);
        client.Status.ShouldBe(isDisconnectRequestedAfterward ? ClientStatus.Disconnected : ClientStatus.Initialized);
    }

    // The disconnection that follows the failed handler completes the pending stop as well
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldLeaveClientDisconnected_WhenInitializedHandlerFailsWhileStopIsPending(bool isConnectRequested)
    {
        await using TestBrokerClient client = new(new HookLogger(), new FakeTimeProvider());
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 0);
        Gate initializedGate = new();
        int initializedCount = 0;
        client.Initialized.AddHandler(async _ =>
        {
            if (Interlocked.Increment(ref initializedCount) > 1)
                return;

            await initializedGate.PassAsync();
            throw new InvalidOperationException("Initialized handler failed.");
        });
        client.Disconnecting.AddHandler(_ =>
        {
            client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.None;
            return ValueTask.CompletedTask;
        });

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();
        client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.Stop;
        Task connectTask = isConnectRequested ? client.ConnectAsync().AsTask() : Task.CompletedTask;
        initializedGate.Open();

        await reconnectTask.WaitAsync(Timeout);
        await connectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(isConnectRequested ? 2 : 1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(isConnectRequested ? ClientStatus.Initialized : ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldBeSuperseded_WhenInitializedHandlerFailsWhileDisconnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        Gate initializedGate = new();
        Gate disconnectingGate = new();
        client.Initialized.AddHandler(async _ =>
        {
            await initializedGate.PassAsync();
            throw new InvalidOperationException("Test");
        });
        client.Disconnecting.AddHandler(_ => disconnectingGate.PassAsync());

        Task connectTask = client.ConnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();
        Task disconnectTask = client.DisconnectAsync().AsTask();
        initializedGate.Open();
        await connectTask.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Disconnecting);

        disconnectingGate.Open();
        await disconnectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotAffectNewConnection_WhenInitializedHandlerFailsAfterReconnect()
    {
        await using TestBrokerClient client = new(new HookLogger());
        Gate initializedGate = new();
        int initializedCount = 0;
        client.Initialized.AddHandler(async _ =>
        {
            // Only the first connect fails
            if (Interlocked.Increment(ref initializedCount) > 1)
                return;

            await initializedGate.PassAsync();
            throw new InvalidOperationException("Test");
        });

        Task connectTask = client.ConnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        initializedGate.Open();
        await connectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnect_WhenDisconnectIsRequestedByConnectCore()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        client.ConnectCoreHandler = async brokerClient => await brokerClient.DisconnectAsync();

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        events.InitializedCount.ShouldBe(0);
        events.DisconnectingCount.ShouldBe(1);
        events.DisconnectedCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnect_WhenDisconnectIsRequestedDuringInitializingHandlers()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        Gate initializingGate = new();
        client.Initializing.AddHandler(_ => initializingGate.PassAsync());

        Task connectTask = client.ConnectAsync().AsTask();
        await initializingGate.WaitUntilEnteredAsync();
        Task disconnectTask = client.DisconnectAsync().AsTask();
        disconnectTask.IsCompleted.ShouldBeFalse();
        initializingGate.Open();
        await Task.WhenAll(connectTask, disconnectTask).WaitAsync(Timeout);

        events.InitializedCount.ShouldBe(0);
        events.DisconnectingCount.ShouldBe(1);
        events.DisconnectedCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenConnectIsRequestedAfterDisconnectWhileConnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        Gate connectGate = new();
        client.ConnectCoreHandler = _ => connectGate.PassAsync();

        Task connectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task disconnectTask = client.DisconnectAsync().AsTask();
        Task secondConnectTask = client.ConnectAsync().AsTask();

        // Superseded, without waiting for the connect
        await disconnectTask.WaitAsync(Timeout);
        secondConnectTask.IsCompleted.ShouldBeFalse();

        connectGate.Open();
        await Task.WhenAll(connectTask, secondConnectTask).WaitAsync(Timeout);

        events.InitializedCount.ShouldBe(1);
        events.DisconnectingCount.ShouldBe(0);
        client.ConnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnect_WhenDisconnectIsRequestedAgainAfterConnectWhileConnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        Gate connectGate = new();
        client.ConnectCoreHandler = _ => connectGate.PassAsync();

        Task connectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task[] tasks = [client.DisconnectAsync().AsTask(), client.ConnectAsync().AsTask(), client.DisconnectAsync().AsTask()];
        connectGate.Open();
        await Task.WhenAll([connectTask, .. tasks]).WaitAsync(Timeout);

        events.InitializedCount.ShouldBe(0);
        events.DisconnectingCount.ShouldBe(1);
        events.DisconnectedCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldThrowAndDisconnect_WhenRequestedWhileConnectingAndHandlerFails()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        Gate connectGate = new();
        client.ConnectCoreHandler = _ => connectGate.PassAsync();

        Task connectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task disconnectTask = client.DisconnectAsync().AsTask();
        connectGate.Open();

        await connectTask.WaitAsync(Timeout);
        await Should.ThrowAsync<NotSupportedException>(disconnectTask.WaitAsync(Timeout));
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldReturnWithoutError_WhenRequestedWhileConnectingAndConnectFails()
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        Gate connectGate = new();
        client.ConnectCoreHandler = async _ =>
        {
            await connectGate.PassAsync();
            throw new InvalidOperationException("Connect failed.");
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task disconnectTask = client.DisconnectAsync().AsTask();
        connectGate.Open();
        await Task.WhenAll(connectTask, disconnectTask).WaitAsync(Timeout);

        events.DisconnectingCount.ShouldBe(0);
        client.DisconnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldDisconnect_WhenInitializedHandlerIsPending()
    {
        await using TestBrokerClient client = new(new HookLogger());
        Gate initializedGate = new();
        client.Initialized.AddHandler(_ => initializedGate.PassAsync());

        Task connectTask = client.ConnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);

        initializedGate.Open();
        await connectTask.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldDisconnectOnceAndLetAllCallersWait_WhenCalledConcurrently(bool isFailing)
    {
        await using TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        Gate disconnectGate = new();
        client.DisconnectCoreHandler = async _ =>
        {
            await disconnectGate.PassAsync();

            if (isFailing)
                throw new NotSupportedException("Disconnect failed.");
        };
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        Task[] disconnectTasks = [client.DisconnectAsync().AsTask(), client.DisconnectAsync().AsTask()];
        await disconnectGate.WaitUntilEnteredAsync();
        client.Status.ShouldBe(ClientStatus.Disconnecting);
        disconnectTasks.ShouldAllBe(disconnectTask => !disconnectTask.IsCompleted);
        disconnectGate.Open();

        foreach (Task disconnectTask in disconnectTasks)
        {
            if (isFailing)
                await Should.ThrowAsync<NotSupportedException>(disconnectTask.WaitAsync(Timeout));
            else
                await disconnectTask.WaitAsync(Timeout);
        }

        client.DisconnectCount.ShouldBe(1);
        events.DisconnectingCount.ShouldBe(1);
        events.DisconnectedCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldDoNothing_WhenDisconnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        Gate disconnectGate = new();
        client.DisconnectCoreHandler = _ => disconnectGate.PassAsync();

        Task disconnectTask = client.DisconnectAsync().AsTask();
        await disconnectGate.WaitUntilEnteredAsync();
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        disconnectGate.Open();
        await disconnectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldReconnectOnceAndLetAllCallersWait_WhenCalledConcurrently()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        Gate disconnectGate = new();
        client.DisconnectCoreHandler = _ => disconnectGate.PassAsync();

        Task firstReconnectTask = client.ReconnectAsync().AsTask();
        await disconnectGate.WaitUntilEnteredAsync();
        Task secondReconnectTask = client.ReconnectAsync().AsTask();
        secondReconnectTask.IsCompleted.ShouldBeFalse();
        disconnectGate.Open();
        await Task.WhenAll(firstReconnectTask, secondReconnectTask).WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldConnect_WhenNeverConnected()
    {
        await using TestBrokerClient client = new(new HookLogger());
        client.ConsumerState.IsKeptStopped = true;

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(0);
        client.ConsumerState.IsKeptStopped.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    // The client would otherwise connect and disconnect in a loop without a pause
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified on purpose, between the calls")]
    public async Task ConnectAsyncAndReconnectAsync_ShouldConnectAfterDelay_WhenHandlerCallsThemAfterFailedInitializedHandler(bool isReconnect)
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        AddFailingHandlers(client, initializedFailures: 2, disconnectingFailures: 0);
        bool isEnabled = true;
        client.Disconnected.AddHandler(_ =>
        {
            if (!isEnabled)
                return ValueTask.CompletedTask;

            return isReconnect ? client.ReconnectAsync() : client.ConnectAsync();
        });

        await Should.ThrowAsync<InvalidOperationException>(client.ConnectAsync().AsTask().WaitAsync(Timeout));
        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.ConnectCount.ShouldBe(1);

        await timeProvider.ElapseNextTimerAsync(BrokerConstants.ConsumerReconnectRetryDelay);
        await AsyncTestingUtil.WaitAsync(() => client.ConnectCount == 2 && client.Status == ClientStatus.Disconnected, Timeout);
        client.ConnectCount.ShouldBe(2);

        await timeProvider.ElapseNextTimerAsync(BrokerConstants.ConsumerReconnectRetryDelay);
        await AsyncTestingUtil.WaitAsync(() => client.Status == ClientStatus.Initialized, Timeout);
        client.ConnectCount.ShouldBe(3);
        client.Status.ShouldBe(ClientStatus.Initialized);
        isEnabled = false;
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldConnectAtOnce_WhenCalledByHandlerAfterEarlierCleanupOfFailedConnection()
    {
        await using TestBrokerClient client = new(new HookLogger(), new ObservableFakeTimeProvider());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 0);
        client.Disconnected.AddHandler(_ => client.DisconnectCount == 2 ? client.ConnectAsync() : ValueTask.CompletedTask);
        await Should.ThrowAsync<InvalidOperationException>(client.ConnectAsync().AsTask().WaitAsync(Timeout));
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        await AsyncTestingUtil.WaitAsync(() => client.Status == ClientStatus.Initialized, Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCount.ShouldBe(3);
    }

    // The task reads the status as soon as the call returns
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The task completes before the disposal")]
    public async Task ReconnectAsync_ShouldReturnOnceDisconnected_WhenSupersededWhileDisconnecting()
    {
        for (int round = 0; round < 200; round++)
        {
            await using TestBrokerClient client = new(new HookLogger());
            Gate disconnectGate = new();
            client.DisconnectCoreHandler = _ => disconnectGate.PassAsync();
            await client.ConnectAsync().AsTask().WaitAsync(Timeout);
            Task reconnectTask = client.ReconnectAsync().AsTask();
            await disconnectGate.WaitUntilEnteredAsync();
            Task disconnectTask = client.DisconnectAsync().AsTask();
            TaskCompletionSource isReading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ClientStatus> statusTask = Task.Run(() =>
            {
                isReading.SetResult();

                while (!reconnectTask.IsCompleted)
                {
                    Thread.SpinWait(1);
                }

                return client.Status;
            });
            await isReading.Task.WaitAsync(Timeout);
            reconnectTask.IsCompleted.ShouldBeFalse();

            disconnectGate.Open();

            (await statusTask.WaitAsync(Timeout)).ShouldBe(ClientStatus.Disconnected);
            await disconnectTask.WaitAsync(Timeout);
            client.ConnectCount.ShouldBe(1);
        }
    }

    // The reconnection isn't dropped because another connect is running, which then fails
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ReconnectAsync_ShouldJoinOngoingConnectAndRetry_WhenItFails()
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        Gate connectGate = new();
        client.ConnectCoreHandler = async _ =>
        {
            await connectGate.PassAsync();

            if (client.ConnectCount == 1)
                throw new InvalidOperationException("Connect failed.");
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task reconnectTask = client.ReconnectAsync().AsTask();
        connectGate.Open();

        await Should.ThrowAsync<InvalidOperationException>(connectTask.WaitAsync(Timeout));
        reconnectTask.IsCompleted.ShouldBeFalse();

        await timeProvider.ElapseNextTimerAsync(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldDoNothing_WhenStopIsPending()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.Stop;

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryBeginDisconnect_ShouldBeginDisconnectingAtOnce(bool isReconnecting)
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        Gate disconnectGate = new();
        client.DisconnectCoreHandler = _ => disconnectGate.PassAsync();

        Func<Task> waitAsync = client.TryBeginDisconnect(isReconnecting).ShouldNotBeNull();

        client.Status.ShouldBe(ClientStatus.Disconnecting);
        client.TryBeginDisconnect(isReconnecting).ShouldBeNull();

        // Without waiting for the function to be invoked
        await disconnectGate.WaitUntilEnteredAsync();
        Task waitTask = waitAsync.Invoke();
        waitTask.IsCompleted.ShouldBeFalse();
        disconnectGate.Open();
        await waitTask.WaitAsync(Timeout);

        client.Status.ShouldBe(isReconnecting ? ClientStatus.Initialized : ClientStatus.Disconnected);
        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(isReconnecting ? 2 : 1);
    }

    [Fact]
    public async Task TryBeginDisconnect_ShouldEndReconnection_WhenInitializedHandlerIsPending()
    {
        await using TestBrokerClient client = new(new HookLogger(), new FakeTimeProvider());
        Gate initializedGate = new();
        client.Initialized.AddHandler(async _ =>
        {
            await initializedGate.PassAsync();
            throw new InvalidOperationException("Initialized handler failed.");
        });

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();
        await client.TryBeginDisconnect(false).ShouldNotBeNull().Invoke().WaitAsync(Timeout);
        await reconnectTask.WaitAsync(Timeout);
        initializedGate.Open();

        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.ConnectCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryBeginDisconnect_ShouldReturnNull_WhenNotConnected(bool isConnecting)
    {
        await using TestBrokerClient client = new(new HookLogger());
        TaskCompletionSource releaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreHandler = _ => new ValueTask(releaseConnect.Task.WaitAsync(Timeout));
        Task connecting = isConnecting ? client.ConnectAsync().AsTask() : Task.CompletedTask;

        client.TryBeginDisconnect(false).ShouldBeNull();

        // The connect isn't canceled
        releaseConnect.SetResult();
        await connecting.WaitAsync(Timeout);
        client.Status.ShouldBe(isConnecting ? ClientStatus.Initialized : ClientStatus.Disconnected);
    }

    [Fact]
    public async Task SupersedeDisconnectRequest_ShouldDoNothing()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.SupersedeDisconnectRequest();

        client.Status.ShouldBe(ClientStatus.Initialized);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryBeginDisconnect_ShouldReturnNull_WhenDisposed(bool isReconnecting)
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await client.DisposeAsync().AsTask().WaitAsync(Timeout);

        client.TryBeginDisconnect(isReconnecting).ShouldBeNull();

        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.ConnectCount.ShouldBe(1);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldReconnect_WhenConnectedAgainAfterDisconnect()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync();
        await client.DisconnectAsync();
        await client.ConnectAsync();

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(3);
        client.DisconnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldConnect_WhenInitializedAndDisconnectingHandlersFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);
        await Should.ThrowAsync<InvalidOperationException>(client.ConnectAsync().AsTask().WaitAsync(Timeout));

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ReconnectAsync_ShouldRetryUntilConnected_WhenConnectFails()
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger, timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);
        client.ConnectCoreHandler = _ => client.ConnectCount < 4
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await timeProvider.WaitForStartedTimersAsync(1);
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay - TimeSpan.FromMilliseconds(1));
        client.ConnectCount.ShouldBe(2);

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await timeProvider.WaitForStartedTimersAsync(2);
        client.ConnectCount.ShouldBe(3);
        reconnectTask.IsCompleted.ShouldBeFalse();

        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        timeProvider.StartedTimers.ShouldBe([BrokerConstants.ConsumerReconnectRetryDelay, BrokerConstants.ConsumerReconnectRetryDelay]);
        isReconnectErrorLogged.ShouldBeTrue();
        client.ConnectCount.ShouldBe(4);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldNotRetry_WhenDisconnectedWhileConnectFails()
    {
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);

        client.ConnectCoreHandler = async brokerClient =>
        {
            await brokerClient.DisconnectAsync();

            throw new InvalidOperationException("Test");
        };

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        isReconnectErrorLogged.ShouldBeFalse();
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldNotReconnect_WhenDisconnectedWhileConnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        ClientEventsCounter events = new(client);
        Gate connectGate = new();
        client.ConnectCoreHandler = _ => connectGate.PassAsync();

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task disconnectTask = client.DisconnectAsync().AsTask();

        // The superseded reconnection returns only once its own transition has ended
        reconnectTask.IsCompleted.ShouldBeFalse();

        connectGate.Open();
        await Task.WhenAll(reconnectTask, disconnectTask).WaitAsync(Timeout);

        events.InitializedCount.ShouldBe(0);
        events.DisconnectingCount.ShouldBe(2);
        events.DisconnectedCount.ShouldBe(2);
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldNotRetry_WhenDisconnectedDuringInitializingHandlersAndConnectFails()
    {
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);
        Gate initializingGate = new();
        client.Initializing.AddHandler(_ => initializingGate.PassAsync());
        client.ConnectCoreHandler = _ => ValueTask.FromException(new InvalidOperationException("Test"));

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await initializingGate.WaitUntilEnteredAsync();
        Task disconnectTask = client.DisconnectAsync().AsTask();
        initializingGate.Open();

        // A retry would log the error, and it never stops since every connect fails
        await Task.WhenAll(reconnectTask, disconnectTask).WaitAsync(Timeout);
        isReconnectErrorLogged.ShouldBeFalse();
        client.ConnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldStopRetrying_WhenDisconnectedDuringRetryDelay()
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.ConnectCoreHandler = _ => ValueTask.FromException(new InvalidOperationException("Test"));

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await timeProvider.WaitForStartedTimersAsync(1);
        reconnectTask.IsCompleted.ShouldBeFalse();

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        // The clock is frozen, so the retry delay never elapses by itself
        await reconnectTask.WaitAsync(Timeout);
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ReconnectAsync_ShouldSucceed_WhenConnectIsRequestedDuringRetryDelay(bool isReconnect)
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.ConnectCoreHandler = _ => client.ConnectCount == 2
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await timeProvider.WaitForStartedTimersAsync(1);
        reconnectTask.IsCompleted.ShouldBeFalse();

        Task requestTask = isReconnect ? client.ReconnectAsync().AsTask() : client.ConnectAsync().AsTask();
        await requestTask.WaitAsync(Timeout);
        await reconnectTask.WaitAsync(Timeout);

        // The ended delay doesn't connect once more
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        client.ConnectCount.ShouldBe(3);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldRetry_WhenInitializedAndDisconnectingHandlersFail()
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 2);

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await timeProvider.ElapseNextTimerAsync(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(3);
        client.DisconnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ReconnectAsync_ShouldGoOnRetrying_WhenConnectRequestedDuringRetryDelayFails()
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 2);
        client.ConnectCoreHandler = _ => client.ConnectCount == 2
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await timeProvider.WaitForStartedTimersAsync(1);
        await Should.ThrowAsync<InvalidOperationException>(client.ConnectAsync().AsTask().WaitAsync(Timeout));
        await timeProvider.WaitForStartedTimersAsync(2);
        reconnectTask.IsCompleted.ShouldBeFalse();

        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(4);
        client.DisconnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task Dispose_ShouldDisconnect()
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        await Task.Run(client.Dispose).WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_ShouldDisconnectWithoutThrowing_WhenConnectIsPending(bool isHandlerFailing)
    {
        TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: isHandlerFailing ? 1 : 0);
        Gate connectGate = new();
        client.ConnectCoreHandler = _ => connectGate.PassAsync();

        Task connectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task disposeTask = client.DisposeAsync().AsTask();
        disposeTask.IsCompleted.ShouldBeFalse();
        connectGate.Open();
        await Task.WhenAll(disposeTask, connectTask).WaitAsync(Timeout);

        events.InitializedCount.ShouldBe(0);
        events.DisconnectingCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldWaitForPendingConnect_WhenItFails()
    {
        TestBrokerClient client = new(new HookLogger());
        Gate connectGate = new();
        client.ConnectCoreHandler = async _ =>
        {
            await connectGate.PassAsync();
            throw new InvalidOperationException("Connect failed.");
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();
        Task disposeTask = client.DisposeAsync().AsTask();
        disposeTask.IsCompleted.ShouldBeFalse();
        connectGate.Open();
        await Task.WhenAll(disposeTask, connectTask).WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldWaitForOngoingDisconnectWithoutThrowing_WhenItFails()
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        Gate disconnectingGate = new();
        client.Disconnecting.AddHandler(async _ =>
        {
            await disconnectingGate.PassAsync();
            throw new InvalidOperationException("Disconnecting handler failed.");
        });

        Task disconnectTask = client.DisconnectAsync().AsTask();
        await disconnectingGate.WaitUntilEnteredAsync();
        Task[] disposeTasks = [client.DisposeAsync().AsTask(), client.DisposeAsync().AsTask()];
        disposeTasks.ShouldAllBe(disposeTask => !disposeTask.IsCompleted);
        disconnectingGate.Open();
        await Should.ThrowAsync<InvalidOperationException>(disconnectTask.WaitAsync(Timeout));
        await Task.WhenAll(disposeTasks).WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldDisconnect_WhenInitializedHandlerWaitsForDisconnect()
    {
        TestBrokerClient client = new(new HookLogger());
        TaskCompletionSource initializedStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource disconnectingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Initialized.AddHandler(async _ =>
        {
            initializedStarted.TrySetResult();
            await disconnectingStarted.Task;
        });
        client.Disconnecting.AddHandler(_ =>
        {
            disconnectingStarted.TrySetResult();
            return ValueTask.CompletedTask;
        });

        Task connectTask = client.ConnectAsync().AsTask();

        try
        {
            await initializedStarted.Task.WaitAsync(Timeout);

            await client.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            disconnectingStarted.TrySetResult();
        }

        await connectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldDisconnect_WhenInitializedHandlerFailsAfterDisposal()
    {
        TestBrokerClient client = new(new HookLogger());
        Gate initializedGate = new();
        client.Initialized.AddHandler(async _ =>
        {
            await initializedGate.PassAsync();
            throw new InvalidOperationException("Initialized handler failed.");
        });

        Task connectTask = client.ConnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();
        await client.DisposeAsync().AsTask().WaitAsync(Timeout);
        connectTask.IsCompleted.ShouldBeFalse();
        initializedGate.Open();
        await connectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is what is tested, and can be repeated")]
    public async Task DisposeAsync_ShouldStopReconnectRetries_WhenDisposedDuringRetryDelay()
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.ConnectCoreHandler = _ => ValueTask.FromException(new InvalidOperationException("Test"));

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await timeProvider.WaitForStartedTimersAsync(1);
        reconnectTask.IsCompleted.ShouldBeFalse();

        await client.DisposeAsync().AsTask().WaitAsync(Timeout);

        // The clock is frozen, so the retry delay never elapses by itself
        await reconnectTask.WaitAsync(Timeout);
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotConnect_WhenDisposed()
    {
        TestBrokerClient client = new(new HookLogger());
        await client.DisposeAsync();

        await client.ConnectAsync();

        client.ConnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    // The handlers fail the first times they're invoked
    private static void AddFailingHandlers(TestBrokerClient client, int initializedFailures, int disconnectingFailures)
    {
        int initializedCount = 0;
        int disconnectingCount = 0;

        client.Initialized.AddHandler(_ => Interlocked.Increment(ref initializedCount) <= initializedFailures
            ? throw new InvalidOperationException("Initialized handler failed.")
            : ValueTask.CompletedTask);

        client.Disconnecting.AddHandler(_ => Interlocked.Increment(ref disconnectingCount) <= disconnectingFailures
            ? throw new NotSupportedException("Disconnecting handler failed.")
            : ValueTask.CompletedTask);
    }

    private sealed class TestBrokerClient : BrokerClient
    {
        private int _connectCount;

        private int _disconnectCount;

        public TestBrokerClient(ISilverbackLogger logger, TimeProvider? timeProvider = null)
            : base("test-client", timeProvider ?? TimeProvider.System, logger)
        {
        }

        public int ConnectCount => _connectCount;

        public int DisconnectCount => _disconnectCount;

        public Func<BrokerClient, ValueTask>? ConnectCoreHandler { get; set; }

        public Func<BrokerClient, ValueTask>? DisconnectCoreHandler { get; set; }

        public Func<ValueTask>? DisconnectingCallback { get; set; }

        protected override ValueTask ConnectCoreAsync()
        {
            Interlocked.Increment(ref _connectCount);
            return ConnectCoreHandler?.Invoke(this) ?? ValueTask.CompletedTask;
        }

        protected override ValueTask DisconnectCoreAsync()
        {
            Interlocked.Increment(ref _disconnectCount);
            return DisconnectCoreHandler?.Invoke(this) ?? ValueTask.CompletedTask;
        }

        private protected override async ValueTask InvokeDisconnectingCallbacksAsync()
        {
            try
            {
                if (DisconnectingCallback != null)
                    await DisconnectingCallback.Invoke();
            }
            catch (Exception ex)
            {
                throw new AggregateException(ex);
            }
        }
    }

    // Holds back the handlers and callbacks that pass through it, until it's opened. Not forever, for a failed assertion not to hang the
    // disposal.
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

    private sealed class ClientEventsCounter
    {
        private int _initializedCount;

        private int _disconnectingCount;

        private int _disconnectedCount;

        public ClientEventsCounter(BrokerClient client)
        {
            client.Initialized.AddHandler(_ =>
            {
                Interlocked.Increment(ref _initializedCount);
                return ValueTask.CompletedTask;
            });

            client.Disconnecting.AddHandler(_ =>
            {
                Interlocked.Increment(ref _disconnectingCount);
                return ValueTask.CompletedTask;
            });

            client.Disconnected.AddHandler(_ =>
            {
                Interlocked.Increment(ref _disconnectedCount);
                return ValueTask.CompletedTask;
            });
        }

        public int InitializedCount => _initializedCount;

        public int DisconnectingCount => _disconnectingCount;

        public int DisconnectedCount => _disconnectedCount;
    }

    // Runs the registered action (once) when the specified event is logged, to deterministically reproduce specific interleavings
    private sealed class HookLogger : ISilverbackLogger, ILogger
    {
        private readonly ConcurrentDictionary<int, Action> _hooks = new();

        public ILogger InnerLogger => this;

        public void OnLog(LogEvent logEvent, Action action) => _hooks[logEvent.EventId.Id] = action;

        public bool IsEnabled(LogEvent logEvent) => true;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (_hooks.TryRemove(eventId.Id, out Action? action))
                action.Invoke();
        }
    }
}
