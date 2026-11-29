// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class BrokerClientTests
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
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);

        int connectAttempts = 0;
        client.ConnectCoreHandler = _ => Interlocked.Increment(ref connectAttempts) == 1
            ? ValueTask.FromException(new InvalidOperationException("Test"))
            : ValueTask.CompletedTask;

        await client.ReconnectAsync().AsTask().WaitAsync(BrokerConstants.ConsumerReconnectRetryDelay + Timeout);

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
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook and the disconnect complete before the disposal")]
    public async Task ReconnectAsync_ShouldStopRetrying_WhenDisconnectedDuringRetryDelay()
    {
        HookLogger logger = new();
        await using TestBrokerClient client = new(logger);
        await client.ConnectAsync();

        bool isReconnectErrorLogged = false;
        logger.OnLog(IntegrationLogEvents.BrokerClientReconnectError, () => isReconnectErrorLogged = true);
        client.ConnectCoreHandler = _ => ValueTask.FromException(new InvalidOperationException("Test"));

        // Everything before the retry delay completes synchronously, so the delay is pending when ReconnectAsync returns
        Task reconnectTask = client.ReconnectAsync().AsTask();
        isReconnectErrorLogged.ShouldBeTrue();
        reconnectTask.IsCompleted.ShouldBeFalse();

        await client.DisconnectAsync();

        // Clearly shorter than the retry delay, which elapses unless the disconnect stops it
        await reconnectTask.WaitAsync(TimeSpan.FromSeconds(1));
        client.ConnectCount.ShouldBe(2);
        client.DisconnectCount.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Disconnected);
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

        public TestBrokerClient(ISilverbackLogger logger)
            : base("test-client", logger)
        {
        }

        public int ConnectCount => _connectCount;

        public int DisconnectCount => _disconnectCount;

        public Func<BrokerClient, ValueTask>? ConnectCoreHandler { get; set; }

        protected override ValueTask ConnectCoreAsync()
        {
            Interlocked.Increment(ref _connectCount);
            return ConnectCoreHandler?.Invoke(this) ?? ValueTask.CompletedTask;
        }

        protected override ValueTask DisconnectCoreAsync()
        {
            Interlocked.Increment(ref _disconnectCount);
            return ValueTask.CompletedTask;
        }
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
