// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class BrokerClientsConnectorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(50);

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task ConnectAsync_ShouldStopRetrying_WhenCanceledWhileWaitingToRetry()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddTransient(_ => Substitute.For<IHostApplicationLifetime>())
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .ManuallyConnect()
                .RetryOnConnectionFailure(TimeSpan.FromMinutes(5))));

        BrokerClientCollection clients = serviceProvider.GetRequiredService<BrokerClientCollection>();
        TaskCompletionSource connectFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBrokerClient client = Substitute.For<IBrokerClient>();
        client.Name.Returns("client");
        client.ConnectAsync().ReturnsForAnyArgs(ValueTask.CompletedTask).AndDoes(_ =>
        {
            connectFailed.TrySetResult();
            throw new InvalidOperationException("Test");
        });
        clients.Add(client);

        IBrokerClientsConnector connector = serviceProvider.GetRequiredService<IBrokerClientsConnector>();
        using CancellationTokenSource cancellationTokenSource = new();
        Task connectTask = connector.ConnectAsync(cancellationTokenSource.Token).AsTask();
        await connectFailed.Task.WaitAsync(Timeout);
        await cancellationTokenSource.CancelAsync();

        await connectTask.WaitAsync(Timeout);

        await client.Received(1).ConnectAsync();
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnectClientAgain_WhenInitializedAndDisconnectingHandlersFailed()
    {
        await using ConnectorHarness harness = new();
        int initializedCount = 0;
        harness.First.Initialized.AddHandler(_ => Interlocked.Increment(ref initializedCount) == 1
            ? throw new InvalidOperationException("Initialized handler failed.")
            : ValueTask.CompletedTask);
        harness.First.Disconnecting.AddHandler(_ => throw new NotSupportedException("Disconnecting handler failed."));

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);

        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Second.Status.ShouldBe(ClientStatus.Initialized);
        harness.CallbacksCount.ShouldBe(0);

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);

        harness.First.Status.ShouldBe(ClientStatus.Initialized);
        harness.First.ConnectCount.ShouldBe(2);
        harness.First.DisconnectCount.ShouldBe(1);
        harness.Second.ConnectCount.ShouldBe(1);
        harness.CallbacksCount.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ConnectAsync_ShouldLetConnectionStartStoppedConsumer_UnlessRetrying()
    {
        ObservableFakeTimeProvider timeProvider = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddTransient(_ => Substitute.For<IHostApplicationLifetime>())
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.ManuallyConnect().RetryOnConnectionFailure(TimeSpan.FromMinutes(1))));

        await using TestBrokerClient client = new();
        List<bool> keptStopped = [];
        client.Initializing.AddHandler(_ =>
        {
            keptStopped.Add(client.ConsumerState.IsKeptStopped);

            // Stopped while connecting, or before the next attempt
            client.ConsumerState.IsKeptStopped = true;

            return keptStopped.Count < 3 ? throw new InvalidOperationException("Initializing handler failed.") : ValueTask.CompletedTask;
        });
        client.ConsumerState.IsKeptStopped = true;
        serviceProvider.GetRequiredService<BrokerClientCollection>().Add(client);
        IBrokerClientsConnector connector = serviceProvider.GetRequiredService<IBrokerClientsConnector>();

        Task connecting = connector.ConnectAsync().AsTask();
        await timeProvider.ElapseNextTimerAsync(TimeSpan.FromMinutes(1));
        await timeProvider.ElapseNextTimerAsync(TimeSpan.FromMinutes(1));
        await connecting.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        keptStopped.ShouldBe([false, true, true]);

        await connector.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        keptStopped.ShouldBe([false, true, true, false]);
    }

    // The host is still retrying the connection of another client
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler completes before the disposal")]
    public async Task ConnectAsync_ShouldNotConnectDisconnectedClientWhileRetrying(bool isConsumerStopped)
    {
        ObservableFakeTimeProvider timeProvider = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddTransient(_ => Substitute.For<IHostApplicationLifetime>())
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.ManuallyConnect().RetryOnConnectionFailure(TimeSpan.FromMinutes(1))));

        await using TestBrokerClient client = new();
        await using TestBrokerClient failingClient = new("failing-client");
        failingClient.Initializing.AddHandler(_ => failingClient.InitializingCount++ == 0
            ? throw new InvalidOperationException("Initializing handler failed.")
            : ValueTask.CompletedTask);
        BrokerClientCollection clients = serviceProvider.GetRequiredService<BrokerClientCollection>();
        clients.Add(client);
        clients.Add(failingClient);
        IBrokerClientsConnector connector = serviceProvider.GetRequiredService<IBrokerClientsConnector>();
        Task connecting = connector.ConnectAsync().AsTask();
        await timeProvider.WaitForStartedTimersAsync(1);
        client.Status.ShouldBe(ClientStatus.Initialized);

        client.ConsumerState.IsKeptStopped = isConsumerStopped;
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync(TimeSpan.FromMinutes(1));
        await connecting.WaitAsync(Timeout);

        failingClient.Status.ShouldBe(ClientStatus.Initialized);
        client.Status.ShouldBe(ClientStatus.Disconnected);

        await connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCount.ShouldBe(2);
        client.ConsumerState.IsKeptStopped.ShouldBeFalse();
    }

    [Fact]
    public async Task Dispose_ShouldPreventFurtherConnects()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddTransient(_ => Substitute.For<IHostApplicationLifetime>())
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.ManuallyConnect()));

        BrokerClientsConnector connector = (BrokerClientsConnector)serviceProvider.GetRequiredService<IBrokerClientsConnector>();

        connector.Dispose();

        await Should.ThrowAsync<ObjectDisposedException>(() => connector.ConnectAsync().AsTask().WaitAsync(Timeout));
    }

    [Fact]
    public async Task ConnectAsync_ShouldWaitForInitializedHandlers_WhenClientIsConnectedAlready()
    {
        await using ConnectorHarness harness = new();
        Gate initializedGate = new();
        harness.First.Initialized.AddHandler(_ => initializedGate.PassAsync());
        Task clientConnectTask = harness.First.ConnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();

        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await WaitUntilAsync(() => harness.Second.Status == ClientStatus.Initialized);
        await Task.Delay(SettleDelay);
        connectTask.IsCompleted.ShouldBeFalse();
        harness.CallbacksCount.ShouldBe(0);

        initializedGate.Open();
        await Task.WhenAll(clientConnectTask, connectTask).WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(1);
    }

    // The cleanup of the failed Initialized handler waits for the calling handler, and so would the connect of the other caller
    [Theory]
    [InlineData("Initializing")]
    [InlineData("Initialized")]
    [InlineData("Disconnecting")]
    [InlineData("Disconnected")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldNotDeadlock_WhenCalledByHandlerWhileOtherCodeIsConnecting(string eventName)
    {
        await using ConnectorHarness harness = new();
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        Gate handlerGate = new();
        int invocationsCount = 0;
        GetEvent(harness.First, eventName).AddHandler(async _ =>
        {
            if (Interlocked.Increment(ref invocationsCount) > 1)
                return;

            await handlerGate.PassAsync();
            await harness.Connector.ConnectAsync();
        });

        Task reconnectTask = harness.First.ReconnectAsync().AsTask();
        await handlerGate.WaitUntilEnteredAsync();
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        handlerGate.Open();

        await Task.WhenAll(reconnectTask, connectTask).WaitAsync(Timeout);
        harness.First.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData("Disconnecting")]
    [InlineData("Disconnected")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldNotDeadlock_WhenCalledByHandlerWhileOtherClientIsRetried(string eventName)
    {
        await using ConnectorHarness harness = new(retryInterval: TimeSpan.FromMinutes(1));
        harness.Second.ConnectCoreHandler = () => harness.Second.ConnectCount < 3
            ? throw new InvalidOperationException("Connect failed.")
            : ValueTask.CompletedTask;
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await harness.TimeProvider.WaitForStartedTimersAsync(1);
        int invocationsCount = 0;
        GetEvent(harness.First, eventName).AddHandler(async _ =>
        {
            if (Interlocked.Increment(ref invocationsCount) == 1)
                await harness.Connector.ConnectAsync();
        });

        await harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout);

        await harness.ElapseRetriesUntilAsync(() => connectTask.IsCompleted);
        await connectTask.WaitAsync(Timeout);
        await WaitUntilAsync(() => harness.First.Status == ClientStatus.Initialized);
        harness.First.Status.ShouldBe(ClientStatus.Initialized);
        harness.Second.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldWaitForConnectsBegunByItself_WhenCalledByHandler()
    {
        await using ConnectorHarness harness = new();
        await harness.First.ConnectAsync().AsTask().WaitAsync(Timeout);
        ClientStatus? firstStatus = null;
        ClientStatus? secondStatus = null;
        ClientStatus? firstStatusInCallback = null;
        harness.Callback = () =>
        {
            firstStatusInCallback = harness.First.Status;
            return Task.CompletedTask;
        };
        harness.First.Disconnected.AddHandler(async _ =>
        {
            await harness.Connector.ConnectAsync();
            firstStatus = harness.First.Status;
            secondStatus = harness.Second.Status;
        });

        await harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout);

        firstStatus.ShouldBe(ClientStatus.Disconnecting);
        secondStatus.ShouldBe(ClientStatus.Initialized);

        // The callbacks wait also for the connects that the handler couldn't wait for
        await WaitUntilAsync(() => firstStatusInCallback != null);
        firstStatusInCallback.ShouldBe(ClientStatus.Initialized);
        harness.CallbacksCount.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldRetryInBackground_WhenCalledByHandlerAndConnectFails()
    {
        await using ConnectorHarness harness = new(retryInterval: TimeSpan.FromMinutes(1));
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.First.ConnectCoreHandler = () => harness.First.ConnectCount < 4
            ? throw new InvalidOperationException("Connect failed.")
            : ValueTask.CompletedTask;
        harness.First.Disconnected.AddHandler(async _ => await harness.Connector.ConnectAsync());

        await harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await harness.ElapseRetriesUntilAsync(() => harness.CallbacksCount == 2);

        harness.First.ConnectCount.ShouldBe(4);
        harness.First.Status.ShouldBe(ClientStatus.Initialized);
        harness.CallbacksCount.ShouldBe(2);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldRepeatOnlyCallbacks_WhenTheyFail()
    {
        await using ConnectorHarness harness = new(retryInterval: TimeSpan.FromMinutes(1));
        harness.Callback = () => harness.CallbacksCount < 3
            ? throw new InvalidOperationException("Callback failed.")
            : Task.CompletedTask;

        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await harness.ElapseRetriesUntilAsync(() => connectTask.IsCompleted);
        await connectTask.WaitAsync(Timeout);

        harness.CallbacksCount.ShouldBe(3);
        harness.First.ConnectCount.ShouldBe(1);

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(3);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldInvokeCallbacksAgain_WhenTheyFailedAndRetryIsDisabled()
    {
        await using ConnectorHarness harness = new();
        harness.Callback = () => harness.CallbacksCount == 1
            ? throw new InvalidOperationException("Callback failed.")
            : Task.CompletedTask;

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(1);

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(2);

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(2);
    }

    [Fact]
    public async Task ConnectAsync_ShouldInvokeCallbacksAgain_WhenClientIsConnectedAgainWhileTheyAreRunning()
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        harness.Callback = () => callbackGate.PassAsync().AsTask();
        Task firstConnectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();

        await harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout);
        Task secondConnectTask = harness.Connector.ConnectAsync().AsTask();
        await WaitUntilAsync(() => harness.First.Status == ClientStatus.Initialized);
        harness.CallbacksCount.ShouldBe(1);
        callbackGate.Open();
        await Task.WhenAll(firstConnectTask, secondConnectTask).WaitAsync(Timeout);

        harness.CallbacksCount.ShouldBe(2);
        harness.MaxParallelCallbacks.ShouldBe(1);
    }

    // Whether the callbacks are due is decided together with the connect, whatever happens to the client in between
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldInvokeCallbacksEachTimeItConnectsClient_WhenItIsDisconnectedConcurrently()
    {
        await using ConnectorHarness harness = new();

        for (int round = 0; round < 1000; round++)
        {
            await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
            int connectsCount = harness.First.ConnectCount;
            int callbacksCount = harness.CallbacksCount;
            using Barrier barrier = new(2);

            Task disconnectTask = Task.Run(async () =>
            {
                barrier.SignalAndWait(Timeout);
                await harness.First.DisconnectAsync();
            });
            Task connectTask = Task.Run(async () =>
            {
                barrier.SignalAndWait(Timeout);
                await harness.Connector.ConnectAsync();
            });
            await Task.WhenAll(disconnectTask, connectTask).WaitAsync(Timeout);

            (harness.CallbacksCount - callbacksCount).ShouldBe(harness.First.ConnectCount - connectsCount, $"Round {round}");
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotInvokeCallbacksAgain_WhenClientIsConnectingAlready()
    {
        await using ConnectorHarness harness = new();
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        await harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout);
        Gate connectGate = new();
        harness.First.ConnectCoreHandler = connectGate.PassAsync;
        Task clientConnectTask = harness.First.ConnectAsync().AsTask();
        await connectGate.WaitUntilEnteredAsync();

        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        connectTask.IsCompleted.ShouldBeFalse();
        connectGate.Open();
        await Task.WhenAll(clientConnectTask, connectTask).WaitAsync(Timeout);

        harness.First.ConnectCount.ShouldBe(2);
        harness.CallbacksCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(ClientStatus.Initialized, 1)]
    [InlineData(ClientStatus.Initializing, 1)]
    [InlineData(ClientStatus.Disconnecting, 2)]
    [InlineData(ClientStatus.Disconnected, 2)]
    public async Task ConnectAsync_ShouldInvokeCallbacksAgainOnlyIfNotConnected_WhenClientIsMocked(ClientStatus status, int expectedCallbacks)
    {
        await using ConnectorHarness harness = new();
        IBrokerClient client = Substitute.For<IBrokerClient>();
        client.Name.Returns("mocked");
        client.Status.Returns(ClientStatus.Disconnected);
        harness.Clients.Add(client);
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(1);
        client.Status.Returns(status);

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);

        harness.CallbacksCount.ShouldBe(expectedCallbacks);
    }

    // The client counts as not connected, since it's about to be disconnected
    [Fact]
    public async Task ConnectAsync_ShouldInvokeCallbacksAgain_WhenStopIsPending()
    {
        await using ConnectorHarness harness = new();
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.First.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.Stop;

        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        connectTask.IsCompleted.ShouldBeFalse();
        harness.First.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.None;
        await harness.First.TryBeginDisconnect(false).ShouldNotBeNull().Invoke().WaitAsync(Timeout);
        await connectTask.WaitAsync(Timeout);

        harness.First.ConnectCount.ShouldBe(2);
        harness.CallbacksCount.ShouldBe(2);
    }

    // The retry would otherwise start the consumer that an error policy is stopping
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldNotSupersedePendingStop_WhenRetrying()
    {
        await using ConnectorHarness harness = new(TimeSpan.FromMinutes(1));
        int failures = 1;
        harness.First.Initializing.AddHandler(_ =>
            failures-- > 0 ? throw new InvalidOperationException("Initializing handler failed.") : ValueTask.CompletedTask);
        harness.Second.Initialized.AddHandler(_ =>
        {
            harness.Second.ConsumerState.IsKeptStopped = true;
            harness.Second.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.Stop;

            return ValueTask.CompletedTask;
        });

        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await harness.ElapseRetriesUntilAsync(() => connectTask.IsCompleted);
        await connectTask.WaitAsync(Timeout);

        harness.First.ConnectCount.ShouldBe(1);
        harness.Second.ConnectCount.ShouldBe(1);
        harness.Second.ConsumerState.IsKeptStopped.ShouldBeTrue();
        harness.Second.ConsumerState.PendingRequest.ShouldBe(ConsumerLifecycleState.Request.Stop);
    }

    [Fact]
    public async Task ConnectAsync_ShouldInitializeOnce_WhenCalledConcurrently()
    {
        await using ConnectorHarness harness = new();
        Gate initializationGate = new();
        int initializationsCount = 0;
        harness.InitializationCallback = () =>
        {
            Interlocked.Increment(ref initializationsCount);

            return initializationGate.PassAsync().AsTask();
        };

        Task firstTask = harness.Connector.ConnectAsync().AsTask();
        await initializationGate.WaitUntilEnteredAsync();
        Task secondTask = harness.Connector.ConnectAsync().AsTask();
        initializationGate.Open();
        await Task.WhenAll(firstTask, secondTask).WaitAsync(Timeout);

        initializationsCount.ShouldBe(1);
        harness.First.ConnectCount.ShouldBe(1);
        harness.First.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback completes before the disposal")]
    public async Task ConnectAsync_ShouldWaitForRunningCallbacks_WhenCanceled()
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        harness.Callback = () => callbackGate.PassAsync().AsTask();
        using CancellationTokenSource cancellationTokenSource = new();
        Task connectTask = harness.Connector.ConnectAsync(cancellationTokenSource.Token).AsTask();
        await callbackGate.WaitUntilEnteredAsync();

        await cancellationTokenSource.CancelAsync();
        harness.Connector.StopWaitingForConnects();
        await Task.Delay(SettleDelay);
        connectTask.IsCompleted.ShouldBeFalse();

        callbackGate.Open();
        await connectTask.WaitAsync(Timeout);
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldThrowWithoutConnecting_WhenCanceledBeforehandOrWhileInitializing(bool isInitializing)
    {
        await using ConnectorHarness harness = new();
        Gate initializationGate = new();
        harness.InitializationCallback = () => initializationGate.PassAsync().AsTask();
        using CancellationTokenSource cancellationTokenSource = new();
        Task connectTask = Task.CompletedTask;

        if (isInitializing)
        {
            connectTask = harness.Connector.ConnectAsync(cancellationTokenSource.Token).AsTask();
            await initializationGate.WaitUntilEnteredAsync();
        }

        await cancellationTokenSource.CancelAsync();
        initializationGate.Open();

        if (!isInitializing)
            connectTask = harness.Connector.ConnectAsync(cancellationTokenSource.Token).AsTask();

        await Should.ThrowAsync<OperationCanceledException>(connectTask.WaitAsync(Timeout));
        harness.First.ConnectCount.ShouldBe(0);
        harness.CallbacksCount.ShouldBe(0);
    }

    [Fact]
    public async Task ConnectAsync_ShouldGoOn_WhenCanceledAfterBeingAccepted()
    {
        await using ConnectorHarness harness = new();
        Gate connectGate = new();
        harness.First.ConnectCoreHandler = connectGate.PassAsync;
        using CancellationTokenSource cancellationTokenSource = new();
        Task connectTask = harness.Connector.ConnectAsync(cancellationTokenSource.Token).AsTask();
        await connectGate.WaitUntilEnteredAsync();

        await cancellationTokenSource.CancelAsync();
        connectTask.IsCompleted.ShouldBeFalse();
        connectGate.Open();
        await connectTask.WaitAsync(Timeout);

        harness.First.Status.ShouldBe(ClientStatus.Initialized);
        harness.CallbacksCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrowWithoutConnecting_WhenCanceledWhileWaitingForEarlierDisconnect()
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        harness.Callback = () => callbackGate.PassAsync().AsTask();
        Task firstConnectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();
        Task disconnectTask = harness.Connector.DisconnectAsync().AsTask();
        using CancellationTokenSource cancellationTokenSource = new();
        Task secondConnectTask = harness.Connector.ConnectAsync(cancellationTokenSource.Token).AsTask();

        await cancellationTokenSource.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(secondConnectTask.WaitAsync(Timeout));
        disconnectTask.IsCompleted.ShouldBeFalse();

        callbackGate.Open();
        await Task.WhenAll(firstConnectTask, disconnectTask).WaitAsync(Timeout);
        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
        harness.First.ConnectCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ConnectAsync_ShouldFollowEarlierDisconnect_WhenItWaitsForCallbacks(bool isFromInside)
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        harness.Callback = () => callbackGate.PassAsync().AsTask();
        Task firstConnectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();
        Task disconnectTask = harness.Connector.DisconnectAsync().AsTask();

        if (isFromInside)
        {
            harness.First.Disconnected.AddHandler(async _ =>
            {
                if (harness.First.DisconnectCount == 1)
                    await harness.Connector.ConnectAsync();
            });
            await harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout);
        }

        Task secondConnectTask = isFromInside ? Task.CompletedTask : harness.Connector.ConnectAsync().AsTask();
        await Task.Delay(SettleDelay);
        secondConnectTask.IsCompleted.ShouldBe(isFromInside);
        harness.Second.Status.ShouldBe(ClientStatus.Initialized);

        callbackGate.Open();
        await Task.WhenAll(firstConnectTask, disconnectTask, secondConnectTask).WaitAsync(Timeout);
        await WaitUntilAsync(() => harness.CallbacksCount == 2);

        harness.First.Status.ShouldBe(ClientStatus.Initialized);
        harness.Second.Status.ShouldBe(ClientStatus.Initialized);
        harness.Second.ConnectCount.ShouldBe(2);
        harness.CallbacksCount.ShouldBe(2);
        harness.MaxParallelCallbacks.ShouldBe(1);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldWaitForInitializationAndKeepClientsDisconnected_WhenConnecting()
    {
        await using ConnectorHarness harness = new();
        Gate initializationGate = new();
        harness.InitializationCallback = () => initializationGate.PassAsync().AsTask();
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await initializationGate.WaitUntilEnteredAsync();

        Task disconnectTask = harness.Connector.DisconnectAsync().AsTask();
        await Task.Delay(SettleDelay);
        disconnectTask.IsCompleted.ShouldBeFalse();
        initializationGate.Open();
        await Task.WhenAll(connectTask, disconnectTask).WaitAsync(Timeout);

        harness.First.ConnectCount.ShouldBe(0);
        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
        harness.CallbacksCount.ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task DisconnectAsync_ShouldWaitForRunningCallbacks()
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        ClientStatus? statusAfterCallback = null;
        harness.Callback = async () =>
        {
            await callbackGate.PassAsync();
            statusAfterCallback = harness.First.Status;
        };
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();

        Task disconnectTask = harness.Connector.DisconnectAsync().AsTask();
        await Task.Delay(SettleDelay);
        disconnectTask.IsCompleted.ShouldBeFalse();
        callbackGate.Open();
        await Task.WhenAll(connectTask, disconnectTask).WaitAsync(Timeout);

        statusAfterCallback.ShouldBe(ClientStatus.Initialized);
        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("shutdown")]
    [InlineData("application-stopping")]
    public async Task DisconnectAsyncAndShutdownAsync_ShouldSkipCallbacksThatHaveNotBegun(string request)
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        harness.Callback = () => callbackGate.PassAsync().AsTask();
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();

        Task requestTask = Task.CompletedTask;

        if (request == "disconnect")
            requestTask = harness.Connector.DisconnectAsync().AsTask();
        else if (request == "shutdown")
            requestTask = harness.Connector.ShutdownAsync().AsTask();
        else
            harness.Connector.StopWaitingForConnects();

        callbackGate.Open();
        await Task.WhenAll(connectTask, requestTask).WaitAsync(Timeout);

        harness.CallbacksCount.ShouldBe(1);
        harness.OtherCallbacksCount.ShouldBe(0);

        await harness.Connector.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(2);
        harness.OtherCallbacksCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectAsync_ShouldInvokeSkippedCallbacks_WhenClientsWereConnectedAgainMeanwhile()
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        harness.Callback = () => callbackGate.PassAsync().AsTask();
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();
        Task disconnectTask = harness.Connector.DisconnectAsync().AsTask();
        callbackGate.Open();
        await Task.WhenAll(connectTask, disconnectTask).WaitAsync(Timeout);

        await harness.Clients.ConnectAllAsync().AsTask().WaitAsync(Timeout);
        harness.OtherCallbacksCount.ShouldBe(0);

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.CallbacksCount.ShouldBe(2);
        harness.OtherCallbacksCount.ShouldBe(1);
    }

    // The callbacks of the producer are synchronous, and recognized only on their own thread
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task DisconnectAsync_ShouldReturnAtOnceAndDisconnectAfterCallbacks_WhenCalledByHandler(bool isProduceCallback)
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        ClientStatus? statusAfterCallback = null;
        harness.Callback = async () =>
        {
            await callbackGate.PassAsync();
            statusAfterCallback = harness.First.Status;
        };
        harness.Second.Disconnected.AddHandler(_ =>
        {
            if (!isProduceCallback)
                return harness.Connector.DisconnectAsync();

            LifecycleCallScope.InvokeCallback(
                harness.Second,
                connector => connector.DisconnectAsync().AsTask().Wait(Timeout).ShouldBeTrue(),
                harness.Connector);

            return ValueTask.CompletedTask;
        });
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();

        await harness.Second.DisconnectAsync().AsTask().WaitAsync(Timeout);
        harness.First.Status.ShouldBe(ClientStatus.Initialized);
        callbackGate.Open();
        await connectTask.WaitAsync(Timeout);
        await WaitUntilAsync(() => harness.First.Status == ClientStatus.Disconnected);

        statusAfterCallback.ShouldBe(ClientStatus.Initialized);
        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified on purpose, between the calls")]
    public async Task DisconnectAsync_ShouldCancelProcessing_WhenCalledByProcessing(bool areCallbacksRunning)
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();

        if (!areCallbacksRunning)
            callbackGate.Open();

        harness.Callback = () => callbackGate.PassAsync().AsTask();
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        consumer.Client.Returns(harness.First);
        ChannelIncarnation incarnation = new(consumer);
        Task processing = Task.CompletedTask;
        harness.First.Disconnecting.AddHandler(_ => new ValueTask(processing.WaitAsync(Timeout)));

        processing = incarnation.RunAsync(async () =>
        {
            await Task.Yield();
            await harness.Connector.DisconnectAsync();

            consumer.Received(1).CancelProcessing(Arg.Any<CancellationToken>());
        });
        await processing.WaitAsync(Timeout);
        callbackGate.Open();
        await connectTask.WaitAsync(Timeout);

        await WaitUntilAsync(() => harness.Clients.All(client => client.Status == ClientStatus.Disconnected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsyncAndShutdownAsync_ShouldReturnAfterFailureOfCallbackIsLogged(bool isShutdown)
    {
        await using ConnectorHarness harness = new();
        Gate callbackGate = new();
        harness.InitializationErrorGate = new Gate();
        harness.Callback = async () =>
        {
            await callbackGate.PassAsync();
            throw new InvalidOperationException("Callback failed.");
        };
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await callbackGate.WaitUntilEnteredAsync();

        Task disconnectTask = isShutdown ? harness.Connector.ShutdownAsync().AsTask() : harness.Connector.DisconnectAsync().AsTask();
        callbackGate.Open();
        await harness.InitializationErrorGate.WaitUntilEnteredAsync();
        await Task.Delay(100);
        disconnectTask.IsCompleted.ShouldBeFalse();

        harness.InitializationErrorGate.Open();
        await Task.WhenAll(connectTask, disconnectTask).WaitAsync(Timeout);
        harness.Clients.ShouldAllBe(client => client.Status == ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsyncAndShutdownAsync_ShouldThrowFailuresOfAllClients(bool isShutdown)
    {
        await using ConnectorHarness harness = new();
        harness.First.Disconnecting.AddHandler(_ => throw new NotSupportedException("First failed."));
        harness.Second.Disconnected.AddHandler(_ => ValueTask.FromException(new FormatException("Second failed.")));
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);

        ValueTask disconnectTask = isShutdown ? harness.Connector.ShutdownAsync() : harness.Connector.DisconnectAsync();
        AggregateException exception = await Should.ThrowAsync<AggregateException>(disconnectTask.AsTask().WaitAsync(Timeout));

        exception.InnerExceptions.Select(innerException => innerException.GetType())
            .ShouldBe([typeof(NotSupportedException), typeof(FormatException)], ignoreOrder: true);
        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Second.Status.ShouldBe(ClientStatus.Disconnected);

        // The connects are allowed again
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.First.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("connect")]
    [InlineData("handler")]
    public async Task DisconnectAsync_ShouldEndOngoingConnects(string waitingFor)
    {
        await using ConnectorHarness harness = new(retryInterval: TimeSpan.FromMinutes(1));
        Gate gate = new();

        if (waitingFor == "retry")
            harness.First.ConnectCoreHandler = () => throw new InvalidOperationException("Connect failed.");
        else if (waitingFor == "connect")
            harness.First.ConnectCoreHandler = gate.PassAsync;
        else
            harness.First.Initialized.AddHandler(_ => gate.PassAsync());

        Task connectTask = harness.Connector.ConnectAsync().AsTask();

        if (waitingFor == "retry")
            await harness.TimeProvider.WaitForStartedTimersAsync(1);
        else
            await gate.WaitUntilEnteredAsync();

        Task disconnectTask = harness.Connector.DisconnectAsync().AsTask();
        await connectTask.WaitAsync(Timeout);

        // Only the connect that has begun isn't interrupted
        if (waitingFor == "connect")
            gate.Open();

        await disconnectTask.WaitAsync(Timeout);
        gate.Open();

        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Second.Status.ShouldBe(ClientStatus.Disconnected);
        harness.CallbacksCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("connector")]
    [InlineData("client")]
    [InlineData("other-client")]
    [InlineData("collection")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ShutdownAsync_ShouldLeaveAllClientsDisconnected_WhenHandlerConnects(string connecting)
    {
        await using ConnectorHarness harness = new();
        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.First.Disconnected.AddHandler(async _ =>
        {
            if (harness.First.DisconnectCount > 1)
                return;

            await WaitUntilAsync(() => harness.Second.Status == ClientStatus.Disconnected);

            await (connecting switch
            {
                "connector" => harness.Connector.ConnectAsync(),
                "client" => harness.First.ConnectAsync(),
                "other-client" => harness.Second.ConnectAsync(),
                _ => harness.Clients.ConnectAllAsync()
            });
        });

        await harness.Connector.ShutdownAsync().AsTask().WaitAsync(Timeout);
        await Task.Delay(SettleDelay);

        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Second.Status.ShouldBe(ClientStatus.Disconnected);
        harness.First.ConnectCount.ShouldBe(1);
        harness.Second.ConnectCount.ShouldBe(1);
        harness.CallbacksCount.ShouldBe(1);

        await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
        harness.Second.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ShutdownAsync_ShouldNotWaitForInitializedHandler()
    {
        await using ConnectorHarness harness = new();
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Gate initializedGate = new();
        initializedGate.Open();
        harness.First.Initialized.AddHandler(async _ =>
        {
            await initializedGate.PassAsync();
            await disconnected.Task;
        });
        harness.First.Disconnected.AddHandler(_ =>
        {
            disconnected.SetResult();
            return ValueTask.CompletedTask;
        });
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();

        await harness.Connector.ShutdownAsync().AsTask().WaitAsync(Timeout);

        await connectTask.WaitAsync(Timeout);
        harness.First.Status.ShouldBe(ClientStatus.Disconnected);
        harness.CallbacksCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopWaitingForConnectsAndDispose_ShouldEndCalls_WithoutDisconnecting(bool isDisposed)
    {
        await using ConnectorHarness harness = new();
        Gate initializedGate = new();
        harness.First.Initialized.AddHandler(_ => initializedGate.PassAsync());
        Task connectTask = harness.Connector.ConnectAsync().AsTask();
        await initializedGate.WaitUntilEnteredAsync();

        if (isDisposed)
            harness.Connector.Dispose();
        else
            harness.Connector.StopWaitingForConnects();

        await connectTask.WaitAsync(Timeout);
        harness.First.Status.ShouldBe(ClientStatus.Initialized);
        harness.CallbacksCount.ShouldBe(0);
        initializedGate.Open();
    }

    // The failures are logged by the clients
    [Theory]
    [InlineData("connect")]
    [InlineData("disconnect")]
    [InlineData("disconnect during callbacks")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsyncAndDisconnectAsync_ShouldNotLeaveExceptionsUnobserved_WhenNotWaitingForFailingClient(string scenario)
    {
        string message = Guid.NewGuid().ToString();
        ConcurrentBag<string> unobservedMessages = [];
        void OnUnobservedException(object? sender, UnobservedTaskExceptionEventArgs args) =>
            args.Exception.Flatten().InnerExceptions.Select(exception => exception.Message).ForEach(unobservedMessages.Add);

        TaskScheduler.UnobservedTaskException += OnUnobservedException;

        try
        {
            await (scenario switch
            {
                "connect" => FailConnectAsync(message),
                "disconnect" => FailDisconnectAsync(message),
                _ => FailDisconnectDuringCallbacksAsync(message)
            });

            // The tasks can still be referenced for a moment
            for (int attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(SettleDelay);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobservedException;
        }

        unobservedMessages.ShouldNotContain(message);

        // The application is stopped while connecting
        static async Task FailConnectAsync(string message)
        {
            await using ConnectorHarness harness = new();
            Gate connectGate = new();
            harness.First.ConnectCoreHandler = async () =>
            {
                await connectGate.PassAsync();
                throw new InvalidOperationException(message);
            };
            Task connectTask = harness.Connector.ConnectAsync().AsTask();
            await connectGate.WaitUntilEnteredAsync();
            harness.Connector.StopWaitingForConnects();
            await connectTask.WaitAsync(Timeout);

            // The canceled wait resumes its caller before it lets go of the connect
            await Task.Delay(SettleDelay);
            connectGate.Open();
            await WaitUntilAsync(() => harness.First.Status == ClientStatus.Disconnected);
        }

        // The handler of a client can't wait for it, and so neither for its failures
        static async Task FailDisconnectAsync(string message)
        {
            await using ConnectorHarness harness = new();
            await harness.Connector.ConnectAsync().AsTask().WaitAsync(Timeout);
            harness.First.Disconnecting.AddHandler(_ => harness.Connector.DisconnectAsync());
            harness.First.Disconnected.AddHandler(_ => throw new InvalidOperationException(message));
            await Should.ThrowAsync<InvalidOperationException>(harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout));
        }

        // The disconnect waits for the callbacks, but the handler that requested it doesn't
        static async Task FailDisconnectDuringCallbacksAsync(string message)
        {
            await using ConnectorHarness harness = new();
            Gate callbackGate = new();
            harness.Callback = () => callbackGate.PassAsync().AsTask();
            Task connectTask = harness.Connector.ConnectAsync().AsTask();
            await callbackGate.WaitUntilEnteredAsync();
            harness.First.Disconnected.AddHandler(_ => harness.Connector.DisconnectAsync());
            harness.Second.Disconnected.AddHandler(_ => throw new InvalidOperationException(message));
            await harness.First.DisconnectAsync().AsTask().WaitAsync(Timeout);
            callbackGate.Open();
            await connectTask.WaitAsync(Timeout);
            await WaitUntilAsync(() => harness.Second.Status == ClientStatus.Disconnected);
        }
    }

    private static AsyncEvent<BrokerClient> GetEvent(BrokerClient client, string eventName) =>
        eventName switch
        {
            "Initializing" => client.Initializing,
            "Initialized" => client.Initialized,
            "Disconnecting" => client.Disconnecting,
            _ => client.Disconnected
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);
        condition.Invoke().ShouldBeTrue();
    }

    // Two clients, and the callbacks invoked by the connector
    private sealed class ConnectorHarness : IAsyncDisposable
    {
        private int _callbacksCount;

        private int _runningCallbacks;

        public ConnectorHarness(TimeSpan? retryInterval = null)
        {
            IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
                .AddSingleton<TimeProvider>(TimeProvider)
                .AddTransient(_ => Substitute.For<IHostApplicationLifetime>())
                .AddFakeLogger()
                .AddSingleton<ILogger<BrokerClientsConnectorService>>(new ConnectorLogger(this))
                .AddSilverback()
                .WithConnectionToMessageBroker(options =>
                {
                    options.ManuallyConnect();

                    if (retryInterval == null)
                        options.DisableRetryOnConnectionFailure();
                    else
                        options.RetryOnConnectionFailure(retryInterval.Value);
                })
                .AddCallback(new ConnectorCallback(this))
                .AddCallback(new OtherConnectorCallback(this)));

            Connector = (BrokerClientsConnector)serviceProvider.GetRequiredService<IBrokerClientsConnector>();
            Clients = serviceProvider.GetRequiredService<BrokerClientCollection>();
            Clients.Add(First);
            Clients.Add(Second);
        }

        public ObservableFakeTimeProvider TimeProvider { get; } = new();

        public BrokerClientsConnector Connector { get; }

        public BrokerClientCollection Clients { get; }

        public TestBrokerClient First { get; } = new("first");

        public TestBrokerClient Second { get; } = new("second");

        public Func<Task> InitializationCallback { get; set; } = () => Task.CompletedTask;

        public Func<Task> Callback { get; set; } = () => Task.CompletedTask;

        // Holds back the code that logs the failure of the connects or of the callbacks
        public Gate? InitializationErrorGate { get; set; }

        public int CallbacksCount => _callbacksCount;

        // The callback that is invoked after the other one returned
        public int OtherCallbacksCount { get; private set; }

        public int MaxParallelCallbacks { get; private set; }

        public Task ElapseRetriesUntilAsync(Func<bool> condition) =>
            WaitUntilAsync(() =>
            {
                TimeProvider.Advance(TimeSpan.FromMinutes(1));

                return condition.Invoke();
            });

        public async ValueTask DisposeAsync()
        {
            await First.DisposeAsync().AsTask().WaitAsync(Timeout);
            await Second.DisposeAsync().AsTask().WaitAsync(Timeout);
        }

        private async Task InvokeCallbackAsync()
        {
            Interlocked.Increment(ref _callbacksCount);
            MaxParallelCallbacks = Math.Max(MaxParallelCallbacks, Interlocked.Increment(ref _runningCallbacks));

            try
            {
                await Callback.Invoke();
            }
            finally
            {
                Interlocked.Decrement(ref _runningCallbacks);
            }
        }

        private sealed class ConnectorCallback : IBrokerClientsConfiguredCallback, IBrokerClientsConnectedCallback
        {
            private readonly ConnectorHarness _harness;

            public ConnectorCallback(ConnectorHarness harness)
            {
                _harness = harness;
            }

            public Task OnBrokerClientsConfiguredAsync(BrokerClientsConfiguredCallbackContext context) => _harness.InitializationCallback.Invoke();

            public Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context) => _harness.InvokeCallbackAsync();
        }

        private sealed class ConnectorLogger : ILogger<BrokerClientsConnectorService>
        {
            private readonly ConnectorHarness _harness;

            public ConnectorLogger(ConnectorHarness harness)
            {
                _harness = harness;
            }

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (eventId == IntegrationLogEvents.BrokerClientsInitializationError.EventId)
                    _harness.InitializationErrorGate?.PassAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        private sealed class OtherConnectorCallback : IBrokerClientsConnectedCallback
        {
            private readonly ConnectorHarness _harness;

            public OtherConnectorCallback(ConnectorHarness harness)
            {
                _harness = harness;
            }

            public Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context)
            {
                _harness.OtherCallbacksCount++;

                return Task.CompletedTask;
            }
        }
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

    private sealed class TestBrokerClient : BrokerClient
    {
        private int _connectCount;

        private int _disconnectCount;

        public TestBrokerClient(string name = "test-client")
            : base(name, TimeProvider.System, Substitute.For<ISilverbackLogger>())
        {
        }

        public int InitializingCount { get; set; }

        public int ConnectCount => _connectCount;

        public int DisconnectCount => _disconnectCount;

        public Func<ValueTask>? ConnectCoreHandler { get; set; }

        protected override ValueTask ConnectCoreAsync()
        {
            Interlocked.Increment(ref _connectCount);

            return ConnectCoreHandler?.Invoke() ?? ValueTask.CompletedTask;
        }

        protected override ValueTask DisconnectCoreAsync()
        {
            Interlocked.Increment(ref _disconnectCount);

            return ValueTask.CompletedTask;
        }
    }
}
