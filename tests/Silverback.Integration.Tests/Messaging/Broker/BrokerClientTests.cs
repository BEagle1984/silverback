// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook and the first call complete before the disposal")]
    public async Task ConnectAsync_ShouldConnectOnce_WhenCalledConcurrently()
    {
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger);
        int initializedCount = 0;
        client.Initialized.AddHandler(_ =>
        {
            Interlocked.Increment(ref initializedCount);
            return ValueTask.CompletedTask;
        });

        using ManualResetEventSlim releaseFirstConnect = new();
        TaskCompletionSource firstConnectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.OnLog(
            IntegrationLogEvents.BrokerClientInitializing,
            () =>
            {
                firstConnectStarted.TrySetResult();
                releaseFirstConnect.Wait(Timeout);
            });

        Task firstConnectTask = Task.Run(() => client.ConnectAsync().AsTask());

        try
        {
            await firstConnectStarted.Task.WaitAsync(Timeout);

            await client.ConnectAsync().AsTask().WaitAsync(Timeout);

            client.Status.ShouldBe(ClientStatus.Initializing);
        }
        finally
        {
            releaseFirstConnect.Set();
        }

        await firstConnectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(1);
        initializedCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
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
    public async Task ConnectAsync_ShouldRethrowHandlerExceptionAndStayInitialized_WhenDisconnectFailsAfterInitializedHandlerFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: int.MaxValue, disconnectingFailures: 1);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        exception.Message.ShouldBe("Initialized handler failed.");
        client.DisconnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnectBeforeConnecting_WhenDisconnectFailedAfterInitializedHandlerFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);
        ConcurrentQueue<int> disconnectCountAtConnect = new();
        client.ConnectCoreHandler = brokerClient =>
        {
            disconnectCountAtConnect.Enqueue(((TestBrokerClient)brokerClient).DisconnectCount);

            return ValueTask.CompletedTask;
        };
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        await client.ConnectAsync();

        disconnectCountAtConnect.ToArray().ShouldBe([0, 1]);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrowAndDisconnectAgainLater_WhenDisconnectBeforeConnectingFails()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 2);
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        NotSupportedException exception = await Should.ThrowAsync<NotSupportedException>(() => client.ConnectAsync().AsTask());

        exception.Message.ShouldBe("Disconnecting handler failed.");
        client.ConnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);

        await client.ConnectAsync();

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler completes before the disposal")]
    public async Task ConnectAsync_ShouldNotConnect_WhenDisconnectIsRequestedWhileDisconnectingAfterDisconnectFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());
        client.Disconnecting.AddHandler(async _ => await client.DisconnectAsync());

        await client.ConnectAsync();

        client.ConnectCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnectAndConnect_WhenDisconnectFailedAgainAfterInitializedHandlerFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 2);
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());
        await Should.ThrowAsync<NotSupportedException>(() => client.DisconnectAsync().AsTask());

        await client.ConnectAsync();

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotDisconnect_WhenDisconnectFailedWithoutFailedConnect()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        await client.ConnectAsync();
        await Should.ThrowAsync<NotSupportedException>(() => client.DisconnectAsync().AsTask());

        await client.ConnectAsync();

        client.ConnectCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisconnectOnce_WhenCalledConcurrentlyAfterDisconnectFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());
        TaskCompletionSource disconnectingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnecting.AddHandler(async _ =>
        {
            disconnectingStarted.TrySetResult();
            await releaseDisconnecting.Task;
        });

        Task connectTask1 = client.ConnectAsync().AsTask();

        try
        {
            await disconnectingStarted.Task.WaitAsync(Timeout);
            Task connectTask2 = client.ConnectAsync().AsTask();
            await connectTask2.WaitAsync(Timeout);

            connectTask1.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            // Released also when the test fails, not to block the disposal
            releaseDisconnecting.TrySetResult();
        }

        await connectTask1.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotResetStatus_WhenInitializedHandlerFailsWhileDisconnecting()
    {
        await using TestBrokerClient client = new(new HookLogger());
        TaskCompletionSource failInitializedHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Initialized.AddHandler(async _ =>
        {
            await failInitializedHandler.Task;

            throw new InvalidOperationException("Test");
        });

        client.Disconnecting.AddHandler(async _ => await releaseDisconnecting.Task);

        Task connectTask = client.ConnectAsync().AsTask();
        Task disconnectTask = client.DisconnectAsync().AsTask();

        client.Status.ShouldBe(ClientStatus.Disconnecting);

        failInitializedHandler.SetResult();
        await Should.ThrowAsync<AggregateException>(() => connectTask.WaitAsync(Timeout));

        client.Status.ShouldBe(ClientStatus.Disconnecting);

        releaseDisconnecting.SetResult();
        await disconnectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotResetStatus_WhenInitializedHandlerFailsAfterReconnect()
    {
        await using TestBrokerClient client = new(new HookLogger());
        TaskCompletionSource failInitializedHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int initializedCount = 0;
        client.Initialized.AddHandler(async _ =>
        {
            // Only the first connect fails
            if (Interlocked.Increment(ref initializedCount) > 1)
                return;

            await failInitializedHandler.Task;

            throw new InvalidOperationException("Test");
        });

        Task connectTask = client.ConnectAsync().AsTask();

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        failInitializedHandler.SetResult();
        await Should.ThrowAsync<AggregateException>(() => connectTask.WaitAsync(Timeout));

        client.ConnectCount.ShouldBe(2);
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
        TaskCompletionSource initializingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseInitializing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Initializing.AddHandler(async _ =>
        {
            initializingStarted.TrySetResult();
            await releaseInitializing.Task;
        });

        Task connectTask = client.ConnectAsync().AsTask();
        await initializingStarted.Task.WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        releaseInitializing.SetResult();
        await connectTask.WaitAsync(Timeout);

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
        TaskCompletionSource connectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreHandler = async _ =>
        {
            connectStarted.TrySetResult();
            await releaseConnect.Task;
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectStarted.Task.WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        releaseConnect.SetResult();
        await connectTask.WaitAsync(Timeout);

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
        TaskCompletionSource connectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreHandler = async _ =>
        {
            connectStarted.TrySetResult();
            await releaseConnect.Task;
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectStarted.Task.WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        releaseConnect.SetResult();
        await connectTask.WaitAsync(Timeout);

        events.InitializedCount.ShouldBe(0);
        events.DisconnectingCount.ShouldBe(1);
        events.DisconnectedCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldLeaveDisconnectPending_WhenDisconnectRequestedWhileConnectingFails()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        client.ConnectCoreHandler = async brokerClient => await brokerClient.DisconnectAsync();

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.IsDisconnectPending.ShouldBeTrue();

        client.ConnectCoreHandler = null;
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.IsDisconnectPending.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotConnect_WhenDisconnectIsRequestedDuringPendingDisconnect()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        client.ConnectCoreHandler = async brokerClient => await brokerClient.DisconnectAsync();
        await client.ConnectAsync();
        client.IsDisconnectPending.ShouldBeTrue();
        client.ConnectCoreHandler = null;
        TaskCompletionSource disconnectingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnecting.AddHandler(async _ =>
        {
            disconnectingStarted.TrySetResult();
            await releaseDisconnecting.Task;
        });

        Task connectTask = client.ConnectAsync().AsTask();
        await disconnectingStarted.Task.WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        releaseDisconnecting.SetResult();
        await connectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldDisconnect_WhenInitializedHandlerIsPending()
    {
        await using TestBrokerClient client = new(new HookLogger());
        TaskCompletionSource releaseInitializedHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Initialized.AddHandler(async _ => await releaseInitializedHandler.Task);

        Task connectTask = client.ConnectAsync().AsTask();

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);

        releaseInitializedHandler.SetResult();
        await connectTask.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook and the first call complete before the disposal")]
    public async Task DisconnectAsync_ShouldDisconnectOnce_WhenCalledConcurrently()
    {
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger);
        int disconnectingCount = 0;
        int disconnectedCount = 0;
        client.Disconnecting.AddHandler(_ =>
        {
            Interlocked.Increment(ref disconnectingCount);
            return ValueTask.CompletedTask;
        });

        client.Disconnected.AddHandler(_ =>
        {
            Interlocked.Increment(ref disconnectedCount);
            return ValueTask.CompletedTask;
        });

        await client.ConnectAsync();

        using ManualResetEventSlim releaseFirstDisconnect = new();
        TaskCompletionSource firstDisconnectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.OnLog(
            IntegrationLogEvents.BrokerClientDisconnecting,
            () =>
            {
                firstDisconnectStarted.TrySetResult();
                releaseFirstDisconnect.Wait(Timeout);
            });

        Task firstDisconnectTask = Task.Run(() => client.DisconnectAsync().AsTask());

        try
        {
            await firstDisconnectStarted.Task.WaitAsync(Timeout);

            await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

            client.Status.ShouldBe(ClientStatus.Disconnecting);
        }
        finally
        {
            releaseFirstDisconnect.Set();
        }

        await firstDisconnectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        disconnectingCount.ShouldBe(1);
        disconnectedCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    // Guards against an implementation that waits for the ongoing disconnect, which would deadlock on a reentrant call
    [Fact]
    public async Task DisconnectAsync_ShouldNotDeadlock_WhenCalledFromDisconnectingHandler()
    {
        await using TestBrokerClient client = new(new HookLogger());
        client.Disconnecting.AddHandler(brokerClient => brokerClient.DisconnectAsync());

        await client.ConnectAsync();

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook and the disconnect complete before the disposal")]
    public async Task ReconnectAsync_ShouldNotDisconnectAgainNorReconnect_WhenDisconnecting()
    {
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger);
        await client.ConnectAsync();

        using ManualResetEventSlim releaseDisconnect = new();
        TaskCompletionSource disconnectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.OnLog(
            IntegrationLogEvents.BrokerClientDisconnecting,
            () =>
            {
                disconnectStarted.TrySetResult();
                releaseDisconnect.Wait(Timeout);
            });

        Task disconnectTask = Task.Run(() => client.DisconnectAsync().AsTask());

        try
        {
            await disconnectStarted.Task.WaitAsync(Timeout);

            await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releaseDisconnect.Set();
        }

        await disconnectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.ConnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryBeginDisconnect_ShouldLetNothingComeBeforeDisconnection(bool isReconnecting)
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        Func<Task> complete = client.TryBeginDisconnect(isReconnecting).ShouldNotBeNull();

        client.Status.ShouldBe(ClientStatus.Disconnecting);
        client.TryBeginDisconnect(isReconnecting).ShouldBeNull();
        Task otherReconnecting = client.ReconnectAsync().AsTask();
        client.DisconnectCount.ShouldBe(0);

        await complete.Invoke().WaitAsync(Timeout);
        await otherReconnecting.WaitAsync(Timeout);

        client.Status.ShouldBe(isReconnecting ? ClientStatus.Initialized : ClientStatus.Disconnected);
        client.DisconnectCount.ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldDisconnectAgain_WhenBegunDisconnectionFails()
    {
        FakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        List<ClientStatus> statuses = [];
        client.Disconnecting.AddHandler(disconnectingClient =>
        {
            statuses.Add(disconnectingClient.Status);
            return ValueTask.CompletedTask;
        });
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);

        // The first attempt runs synchronously until the delay
        Func<Task> complete = client.TryBeginDisconnect(true).ShouldNotBeNull();
        Task reconnecting = complete.Invoke();
        client.Status.ShouldBe(ClientStatus.Initialized);
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnecting.WaitAsync(Timeout);

        statuses.ShouldBe([ClientStatus.Disconnecting, ClientStatus.Disconnecting]);
        client.ConnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task TryBeginDisconnect_ShouldCancelReconnectionBeingRetried()
    {
        FakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);

        // The first attempt runs synchronously until the delay and leaves the client connected
        Task reconnecting = client.ReconnectAsync().AsTask();
        client.Status.ShouldBe(ClientStatus.Initialized);

        Func<Task> complete = client.TryBeginDisconnect(false).ShouldNotBeNull();
        await complete.Invoke().WaitAsync(Timeout);
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnecting.WaitAsync(Timeout);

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryBeginDisconnect_ShouldReconnectOnlyIfRequestIsSuperseded_WhenPreviousDisconnectFailed(bool isSuperseded)
    {
        await using TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        await Should.ThrowAsync<NotSupportedException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));
        client.Status.ShouldBe(ClientStatus.Initialized);

        if (isSuperseded)
        {
            lock (client.ConnectionLock)
            {
                client.SupersedeDisconnectRequest();
            }
        }

        Func<Task> complete = client.TryBeginDisconnect(true).ShouldNotBeNull();
        await complete.Invoke().WaitAsync(Timeout);

        client.Status.ShouldBe(isSuperseded ? ClientStatus.Initialized : ClientStatus.Disconnected);
        client.ConnectCount.ShouldBe(isSuperseded ? 2 : 1);
    }

    [Fact]
    public async Task SupersedeDisconnectRequest_ShouldBeIgnored_WhenClientIsBeingDisposed()
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseDisconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnecting.AddHandler(async _ => await releaseDisconnect.Task.WaitAsync(Timeout));
        Task disposing = client.DisposeAsync().AsTask();
        await AsyncTestingUtil.WaitAsync(() => client.Status == ClientStatus.Disconnecting, Timeout);

        lock (client.ConnectionLock)
        {
            client.SupersedeDisconnectRequest();
        }

        releaseDisconnect.SetResult();
        await disposing.WaitAsync(Timeout);

        await Should.NotThrowAsync(client.DisconnectAsync().AsTask().WaitAsync(Timeout));
        await Should.NotThrowAsync(client.DisposeAsync().AsTask().WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryBeginDisconnect_ShouldReturnNull_WhenDisposed(bool isReconnecting)
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        await Should.ThrowAsync<NotSupportedException>(client.DisposeAsync().AsTask().WaitAsync(Timeout));
        client.Status.ShouldBe(ClientStatus.Initialized);

        // E.g. the disposal was still waiting for an ongoing connect. The next one disconnects the client.
        client.TryBeginDisconnect(isReconnecting).ShouldBeNull();
        await client.DisposeAsync().AsTask().WaitAsync(Timeout);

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
    public async Task ReconnectAsync_ShouldDisconnectBeforeConnecting_WhenDisconnectFailedAfterInitializedHandlerFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldRetry_WhenConnectFails()
    {
        FakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger, timeProvider);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);

        int connectAttempts = 0;
        client.ConnectCoreHandler = _ => Interlocked.Increment(ref connectAttempts) == 1
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        Task reconnectTask = client.ReconnectAsync().AsTask();
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay - TimeSpan.FromMilliseconds(1));
        client.ConnectCount.ShouldBe(2);

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await reconnectTask.WaitAsync(Timeout);

        isReconnectErrorLogged.ShouldBeTrue();
        client.ConnectCount.ShouldBe(3);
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
        await client.ConnectAsync();
        ClientEventsCounter events = new(client);
        TaskCompletionSource connectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreHandler = async _ =>
        {
            connectStarted.TrySetResult();
            await releaseConnect.Task;
        };

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await connectStarted.Task.WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        releaseConnect.SetResult();
        await reconnectTask.WaitAsync(Timeout);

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
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);

        TaskCompletionSource initializingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseInitializing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Initializing.AddHandler(async _ =>
        {
            initializingStarted.TrySetResult();
            await releaseInitializing.Task;
        });

        client.ConnectCoreHandler = _ => ValueTask.FromException(new InvalidOperationException("Test"));

        Task reconnectTask = client.ReconnectAsync().AsTask();
        await initializingStarted.Task.WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        releaseInitializing.SetResult();

        // A retry would log the error, and it never stops since every connect fails
        await reconnectTask.WaitAsync(Timeout);
        isReconnectErrorLogged.ShouldBeFalse();
        client.ConnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook and the disconnect complete before the disposal")]
    public async Task ReconnectAsync_ShouldStopRetrying_WhenDisconnectedDuringRetryDelay()
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger, timeProvider);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);
        client.ConnectCoreHandler = _ => ValueTask.FromException(new InvalidOperationException("Test"));

        // Everything before the retry delay completes synchronously, so the delay is pending when ReconnectAsync returns
        Task reconnectTask = client.ReconnectAsync().AsTask();
        isReconnectErrorLogged.ShouldBeTrue();
        reconnectTask.IsCompleted.ShouldBeFalse();

        await client.DisconnectAsync();

        // The clock is frozen, so the retry delay never elapses unless the disconnect stops it
        await reconnectTask.WaitAsync(Timeout);
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldStopRetrying_WhenConnectedDuringRetryDelay()
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger, timeProvider);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);

        int connectAttempts = 0;
        client.ConnectCoreHandler = _ => Interlocked.Increment(ref connectAttempts) == 1
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        // Everything before the retry delay completes synchronously, so the delay is pending when ReconnectAsync returns
        Task reconnectTask = client.ReconnectAsync().AsTask();
        isReconnectErrorLogged.ShouldBeTrue();
        reconnectTask.IsCompleted.ShouldBeFalse();

        await client.ConnectAsync();
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(3);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook completes before the disposal")]
    public async Task ReconnectAsync_ShouldStopRetrying_WhenConnectedRightAfterItsConnectFailed()
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger, timeProvider);
        await client.ConnectAsync();

        int connectAttempts = 0;
        client.ConnectCoreHandler = _ => Interlocked.Increment(ref connectAttempts) == 1
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        // The error is logged once the failed connect reset the status, before the reconnect handles the failure
        Task? connectTask = null;
        logger.OnLog(IntegrationLogEvents.BrokerClientInitializeError, () => connectTask = client.ConnectAsync().AsTask());

        // Everything before the retry delay completes synchronously, so the delay is pending when ReconnectAsync returns
        Task reconnectTask = client.ReconnectAsync().AsTask();
        await connectTask.ShouldNotBeNull().WaitAsync(Timeout);
        reconnectTask.IsCompleted.ShouldBeFalse();
        client.ConnectCount.ShouldBe(3);
        client.Status.ShouldBe(ClientStatus.Initialized);

        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        client.ConnectCount.ShouldBe(3);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldRetry_WhenItsConnectFailsAndCleanupFails()
    {
        ObservableFakeTimeProvider timeProvider = new();
        await using TestBrokerClient client = new(new HookLogger(), timeProvider);
        await client.ConnectAsync();
        int initializedCount = 0;
        int disconnectingCount = 0;

        // The connect of the reconnect fails and so does its cleanup, leaving the client initialized
        client.Initialized.AddHandler(_ => Interlocked.Increment(ref initializedCount) == 1
            ? throw new InvalidOperationException("Initialized handler failed.")
            : ValueTask.CompletedTask);

        client.Disconnecting.AddHandler(_ => Interlocked.Increment(ref disconnectingCount) == 2
            ? throw new NotSupportedException("Disconnecting handler failed.")
            : ValueTask.CompletedTask);

        Task reconnectTask = client.ReconnectAsync().AsTask();
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        initializedCount.ShouldBe(2);
        client.ConnectCount.ShouldBe(3);
        client.DisconnectCount.ShouldBe(2);
        client.IsDisconnectPending.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldRetry_WhenConnectedDuringRetryDelayButConnectAndCleanupFail()
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger, timeProvider);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);

        int connectAttempts = 0;
        client.ConnectCoreHandler = _ => Interlocked.Increment(ref connectAttempts) == 1
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        // The connect during the delay fails and so does its cleanup, leaving the client initialized
        int initializedCount = 0;
        int disconnectingCount = 0;
        client.Initialized.AddHandler(_ => Interlocked.Increment(ref initializedCount) == 1
            ? throw new InvalidOperationException("Initialized handler failed.")
            : ValueTask.CompletedTask);

        client.Disconnecting.AddHandler(_ => Interlocked.Increment(ref disconnectingCount) == 2
            ? throw new NotSupportedException("Disconnecting handler failed.")
            : ValueTask.CompletedTask);

        // Everything before the retry delay completes synchronously, so the delay is pending when ReconnectAsync returns
        Task reconnectTask = client.ReconnectAsync().AsTask();
        isReconnectErrorLogged.ShouldBeTrue();
        reconnectTask.IsCompleted.ShouldBeFalse();

        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());
        client.IsDisconnectPending.ShouldBeTrue();
        timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnectTask.WaitAsync(Timeout);

        initializedCount.ShouldBe(2);
        client.ConnectCount.ShouldBe(4);
        client.DisconnectCount.ShouldBe(2);
        client.IsDisconnectPending.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task Dispose_ShouldDisconnect()
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync();

        client.Dispose();

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldDisconnect_WhenDisconnectFailedAfterInitializedHandlerFailed()
    {
        await using TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        await client.DisconnectAsync();

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);

        await client.ConnectAsync();
        await client.ConnectAsync();

        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task DisposeAsync_ShouldDisconnect_WhenDisconnectFailedAfterInitializedHandlerFailed()
    {
        TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 1, disconnectingFailures: 1);
        await Should.ThrowAsync<InvalidOperationException>(() => client.ConnectAsync().AsTask());

        await client.DisposeAsync();

        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldDisconnect_WhenConnectIsPending()
    {
        TestBrokerClient client = new(new HookLogger());
        ClientEventsCounter events = new(client);
        TaskCompletionSource connectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreHandler = async _ =>
        {
            connectStarted.TrySetResult();
            await releaseConnect.Task;
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectStarted.Task.WaitAsync(Timeout);
        Task disposeTask = client.DisposeAsync().AsTask();
        bool isDisposedBeforeConnectCompleted = disposeTask.IsCompleted;
        releaseConnect.SetResult();
        await disposeTask.WaitAsync(Timeout);
        await connectTask.WaitAsync(Timeout);

        isDisposedBeforeConnectCompleted.ShouldBeFalse();
        events.InitializedCount.ShouldBe(0);
        events.DisconnectingCount.ShouldBe(1);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldDisconnect_WhenDisconnectFailsWhileConnectIsPending()
    {
        TestBrokerClient client = new(new HookLogger());
        AddFailingHandlers(client, initializedFailures: 0, disconnectingFailures: 1);
        TaskCompletionSource connectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreHandler = async _ =>
        {
            connectStarted.TrySetResult();
            await releaseConnect.Task;
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectStarted.Task.WaitAsync(Timeout);
        Task disposeTask = client.DisposeAsync().AsTask();
        releaseConnect.SetResult();
        await disposeTask.WaitAsync(Timeout);
        await connectTask.WaitAsync(Timeout);

        client.DisconnectCount.ShouldBe(1);
        client.IsDisconnectPending.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldWaitForPendingConnect_WhenItFails()
    {
        TestBrokerClient client = new(new HookLogger());
        TaskCompletionSource connectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreHandler = async _ =>
        {
            connectStarted.TrySetResult();
            await releaseConnect.Task;

            throw new InvalidOperationException("Connect failed.");
        };

        Task connectTask = client.ConnectAsync().AsTask();
        await connectStarted.Task.WaitAsync(Timeout);
        Task disposeTask = client.DisposeAsync().AsTask();
        bool isDisposedBeforeConnectFailed = disposeTask.IsCompleted;
        releaseConnect.SetResult();
        await disposeTask.WaitAsync(Timeout);
        await Should.ThrowAsync<InvalidOperationException>(() => connectTask.WaitAsync(Timeout));

        isDisposedBeforeConnectFailed.ShouldBeFalse();
        client.DisconnectCount.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldWaitForOngoingDisconnect_WhenItFails()
    {
        TestBrokerClient client = new(new HookLogger());
        await client.ConnectAsync();
        TaskCompletionSource disconnectingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int disconnectingCount = 0;
        client.Disconnecting.AddHandler(async _ =>
        {
            if (Interlocked.Increment(ref disconnectingCount) > 1)
                return;

            disconnectingStarted.TrySetResult();
            await releaseDisconnecting.Task;

            throw new InvalidOperationException("Disconnecting handler failed.");
        });

        Task disconnectTask = client.DisconnectAsync().AsTask();
        await disconnectingStarted.Task.WaitAsync(Timeout);
        Task disposeTask = client.DisposeAsync().AsTask();
        bool isDisposedBeforeDisconnectFailed = disposeTask.IsCompleted;
        releaseDisconnecting.SetResult();
        await Should.ThrowAsync<AggregateException>(() => disconnectTask.WaitAsync(Timeout));
        await disposeTask.WaitAsync(Timeout);

        isDisposedBeforeDisconnectFailed.ShouldBeFalse();
        disconnectingCount.ShouldBe(2);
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
        TaskCompletionSource initializedStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Initialized.AddHandler(async _ =>
        {
            initializedStarted.TrySetResult();
            await releaseInitialized.Task;

            throw new InvalidOperationException("Initialized handler failed.");
        });

        Task connectTask = client.ConnectAsync().AsTask();
        bool isConnectCompletedBeforeRelease;

        try
        {
            await initializedStarted.Task.WaitAsync(Timeout);

            await client.DisposeAsync().AsTask().WaitAsync(Timeout);
            isConnectCompletedBeforeRelease = connectTask.IsCompleted;
        }
        finally
        {
            releaseInitialized.TrySetResult();
        }

        await Should.ThrowAsync<AggregateException>(() => connectTask.WaitAsync(Timeout));

        isConnectCompletedBeforeRelease.ShouldBeFalse();
        client.DisconnectCount.ShouldBe(1);
        client.IsDisconnectPending.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisposeAsync_ShouldStopReconnectRetries_WhenDisposedDuringRetryDelay()
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        TestBrokerClient client = new(logger, timeProvider);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);
        client.ConnectCoreHandler = _ => ValueTask.FromException(new InvalidOperationException("Test"));

        // Everything before the retry delay completes synchronously, so the delay is pending when ReconnectAsync returns
        Task reconnectTask = client.ReconnectAsync().AsTask();
        isReconnectErrorLogged.ShouldBeTrue();
        reconnectTask.IsCompleted.ShouldBeFalse();

        await client.DisposeAsync().AsTask().WaitAsync(Timeout);

        // The clock is frozen, so the retry delay never elapses unless the disposal stops it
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

        public bool IsLost { get; set; }

        private protected override bool IsConnectionLost => IsLost;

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

        private protected override ValueTask InvokeDisconnectingCallbacksAsync() =>
            DisconnectingCallback?.Invoke() ?? ValueTask.CompletedTask;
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
