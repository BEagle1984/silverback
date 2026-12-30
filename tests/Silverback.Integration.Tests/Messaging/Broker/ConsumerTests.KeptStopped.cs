// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public partial class ConsumerTests
{
    public enum StoppedDuring
    {
        ConnectCore,

        InitializingHandlers,

        InitializedHandlers
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ReconnectAsync_ShouldNotStartConsumer_WhenStoppedByUser(bool isStoppedWhileReconnecting)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        if (isStoppedWhileReconnecting)
            client.DisconnectCoreCallback = () => consumer.StopAsync();
        else
            await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        client.DisconnectCoreCallback = null;
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    public async Task ReconnectAsync_ShouldStartConsumer_WhenNotStoppedByUser()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(2);
        consumer.StartCalls.ShouldBe(2);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
    }

    [Theory]
    [InlineData(StoppedDuring.ConnectCore, false)]
    [InlineData(StoppedDuring.ConnectCore, true)]
    [InlineData(StoppedDuring.InitializingHandlers, false)]
    [InlineData(StoppedDuring.InitializingHandlers, true)]
    [InlineData(StoppedDuring.InitializedHandlers, false)]
    [InlineData(StoppedDuring.InitializedHandlers, true)]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The change is meant to be seen")]
    public async Task StopAsync_ShouldNotBeUndoneByConnection_WhenConnectWasRequestedBefore(StoppedDuring stoppedDuring, bool isConnectedBefore)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        TestConsumer? consumer = null;
        bool mustStop = !isConnectedBefore;

        async ValueTask StopDuringAsync(StoppedDuring current)
        {
            if (mustStop && current == stoppedDuring)
                await consumer!.StopAsync().AsTask().WaitAsync(Timeout);
        }

        client.Initializing.AddHandler(_ => StopDuringAsync(StoppedDuring.InitializingHandlers));
        client.ConnectCoreCallback = () => StopDuringAsync(StoppedDuring.ConnectCore);
        client.Initialized.AddHandler(_ => StopDuringAsync(StoppedDuring.InitializedHandlers));
        consumer = CreateConsumerStartedByClient(client);
        using TestConsumer consumerDisposable = consumer;

        if (isConnectedBefore)
        {
            await client.ConnectAsync().AsTask().WaitAsync(Timeout);
            consumer.StartedAndNotStopping.ShouldBeTrue();
            await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
            mustStop = true;
        }

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.Started.ShouldBeFalse();
        consumer.StartCalls.ShouldBe(isConnectedBefore ? 1 : 0);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldStartConsumer_WhenStoppedBefore(bool isStoppedByErrorPolicy)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        if (isStoppedByErrorPolicy)
        {
            Request(consumer, isReconnect: false, consumer.ProcessingToken);
            await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
        }
        else
        {
            await consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        }

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotStartConsumer_WhenStoppedByUserAndClientIsConnected()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        // Does nothing, also for the next reconnection
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        consumer.Started.ShouldBeFalse();
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotLetReconnectionStartConsumer_WhenStoppedByUserAfterFailedDisconnection()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");
        await Should.ThrowAsync<InvalidOperationException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));
        client.DisconnectCoreCallback = null;
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        // Does nothing, since the client is still connected
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectAsync_ShouldLetReconnectionStartConsumer_UnlessStoppedAfterward(bool isDisconnectRequested, bool isStoppedAfterward)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDisconnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectCoreCallback = () => new ValueTask(releaseDisconnection.Task);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        Task reconnecting = client.ReconnectAsync().AsTask();
        await WaitUntilAsync(() => client.DisconnectCalls == 1);

        if (isDisconnectRequested)
            await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        if (isStoppedAfterward)
            await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        releaseDisconnection.SetResult();
        await reconnecting.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(2);
        consumer.Started.ShouldBe(!isStoppedAfterward);
    }

    [Fact]
    public async Task ConnectAsync_ShouldStartConsumer_WhenRepeatedAfterFailureAndStop()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        client.ConnectCoreCallback = () => throw new InvalidOperationException("Connect failed");
        await Should.ThrowAsync<InvalidOperationException>(client.ConnectAsync().AsTask().WaitAsync(Timeout));
        client.ConnectCoreCallback = null;
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    public async Task RetryConnectAsync_ShouldNotStartConsumer_WhenStoppedMeanwhile()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        client.ConnectCoreCallback = () => throw new InvalidOperationException("Connect failed");
        await Should.ThrowAsync<InvalidOperationException>(client.ConnectAsync().AsTask().WaitAsync(Timeout));
        client.ConnectCoreCallback = null;
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await client.RetryConnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldStartStoppedConsumer_WhenClientWasNeverConnected()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    public async Task ReconnectAsync_ShouldNotStartStoppedConsumer_WhenIgnoredDuringFirstConnection()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        TaskCompletionSource releaseConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectCoreCallback = () => new ValueTask(releaseConnection.Task);
        Task connecting = client.ConnectAsync().AsTask();
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        releaseConnection.SetResult();
        await connecting.WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.Started.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task StopAsync_ShouldLastAfterRequestedReconnection_WhenEarlierDisconnectFailed()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");
        await Should.ThrowAsync<InvalidOperationException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        client.DisconnectCoreCallback = async () => await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await consumer.TriggerReconnectAsync();
        await WaitUntilAsync(() => client.ConnectCalls == 2 && client.Status == ClientStatus.Initialized);
        await Task.Delay(SettleDelay);

        client.DisconnectCoreCallback = null;
        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    // The retry would otherwise replace the stop: the client would stay connected with the consumer stopped, and ConnectAsync do nothing
    [Fact]
    public async Task ReconnectAsync_ShouldStopRetrying_WhenStopOfErrorPolicyIsPending()
    {
        ObservableFakeTimeProvider timeProvider = new();
        TestBrokerClient client = new(timeProvider);
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");
        Task reconnecting = client.ReconnectAsync().AsTask();
        await WaitUntilAsync(() => client.DisconnectCalls == 1 && client.Status == ClientStatus.Initialized);
        client.DisconnectCoreCallback = null;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        int drainCalls = consumer.DrainCalls;
        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == drainCalls + 1);

        await timeProvider.ElapseNextTimerAsync(BrokerConstants.ConsumerReconnectRetryDelay);
        await reconnecting.WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCalls.ShouldBe(1);

        releaseDrain.SetResult();
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
        client.ConnectCalls.ShouldBe(1);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    // The disconnection that follows the failed connect completes the stop: the client would otherwise stay connected with the consumer stopped,
    // and ConnectAsync do nothing
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler completes before the disposal")]
    public async Task ConnectAsync_ShouldNotBeRetried_WhenItFailsWhileStopOfErrorPolicyIsPending(bool isReconnecting)
    {
        TestBrokerClient client = new(new ObservableFakeTimeProvider());
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);

        if (isReconnecting)
            await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        int connectCalls = client.ConnectCalls + 1;
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Initialized.AddHandler(async _ =>
        {
            if (client.ConnectCalls != connectCalls)
                return;

            await WaitUntilAsync(() => consumer.StartedAndNotStopping);
            int drainCalls = consumer.DrainCalls;
            consumer.DrainGate = releaseDrain.Task;
            Request(consumer, isReconnect: false, consumer.ProcessingToken);
            await WaitUntilAsync(() => consumer.DrainCalls == drainCalls + 1);

            throw new InvalidOperationException("Initialized handler failed.");
        });

        Task connecting = isReconnecting ? client.ReconnectAsync().AsTask() : client.ConnectAsync().AsTask();
        await WaitUntilAsync(() => client.ConnectCalls == connectCalls && client.Status == ClientStatus.Disconnecting);
        releaseDrain.SetResult();

        if (isReconnecting)
        {
            await connecting.WaitAsync(Timeout);
        }
        else
        {
            await Should.ThrowAsync<AggregateException>(connecting.WaitAsync(Timeout));
            await client.RetryConnectAsync().AsTask().WaitAsync(Timeout);
        }

        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.ConnectCalls.ShouldBe(connectCalls);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    // The connect is requested after the stop, and the client must be disconnected first in any case
    [Fact]
    public async Task ConnectAsync_ShouldStartConsumer_WhenStopOfErrorPolicyIsPendingAndEarlierConnectCouldNotBeCleanedUp()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        client.ConnectCoreCallback = () => client.DisconnectAsync();
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.IsDisconnectPending.ShouldBeTrue();
        client.ConnectCoreCallback = null;
        client.DisconnectCoreCallback = null;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        int drainCalls = consumer.DrainCalls;
        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == drainCalls + 1);

        Task connecting = client.ConnectAsync().AsTask();
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnecting);
        releaseDrain.SetResult();
        await connecting.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(2);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ConnectAsync_ShouldNotStartConsumer_WhenStoppedWhileCompletingEarlierDisconnection()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);

        // The disconnection requested while connecting fails: the next connect must repeat it first
        client.ConnectCoreCallback = () => client.DisconnectAsync();
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.IsDisconnectPending.ShouldBeTrue();
        client.ConnectCoreCallback = null;
        client.DisconnectCoreCallback = () => consumer.StopAsync();

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCoreCallback = null;
        client.ConnectCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    // The client is still initialized, but the connect repeats the disconnection first
    [Fact]
    public async Task ConnectAsync_ShouldStartConsumer_WhenStoppedAfterFailedConnectCouldNotBeCleanedUp()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        client.ConnectCoreCallback = () => client.DisconnectAsync();
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        client.IsDisconnectPending.ShouldBeTrue();
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCoreCallback = null;
        client.DisconnectCoreCallback = null;
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(2);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ConnectAsync_ShouldStartConsumer_WhenStoppedBeforeDisconnectIsRequestedAndSupersededWhileConnecting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        client.ConnectCoreCallback = async () =>
        {
            await consumer.StopAsync();
            await client.DisconnectAsync();
            await client.ConnectAsync();
        };

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(1);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectAsync_ShouldNotStartConsumer_WhenStoppedAndDisconnectionFailed(bool isStoppedByErrorPolicy)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");

        if (isStoppedByErrorPolicy)
        {
            Request(consumer, isReconnect: false, consumer.ProcessingToken);
            await WaitUntilAsync(() => client.DisconnectCalls == 1 && client.Status == ClientStatus.Initialized);
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));
            await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        }

        client.DisconnectCoreCallback = null;

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task ReconnectAsync_ShouldLetPendingStopDisconnectClient()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;

        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StopCalls == 1);
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCalls.ShouldBe(0);

        releaseStop.SetResult();
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
        await Task.Delay(SettleDelay);

        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.ConnectCalls.ShouldBe(1);
        consumer.Started.ShouldBeFalse();

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task StartAsync_ShouldLetNextConnectionStartConsumer_WhenClientIsNotConnected()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        client.DisconnectCoreCallback = async () =>
            await Should.ThrowAsync<InvalidOperationException>(consumer.StartAsync().AsTask().WaitAsync(Timeout));

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(2);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    public async Task StartAsync_ShouldNotLetConnectionStartConsumer_WhenStopOfErrorPolicyIsPending()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        client.DisconnectCoreCallback = () => throw new InvalidOperationException("Disconnect failed");
        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        releaseDrain.SetResult();
        await WaitUntilAsync(() => client.DisconnectCalls == 1 && client.Status == ClientStatus.Initialized);
        client.DisconnectCoreCallback = null;

        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.ConnectCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
    }

    [Fact]
    public async Task StopAsync_ShouldKeepConsumerStopped_WhenEarlierStartIsStillWaiting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseFirstStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseFirstStop.Task;
        Task firstStopping = consumer.StopAsync().AsTask();
        Task starting = consumer.StartAsync().AsTask();
        Task stopping = consumer.StopAsync().AsTask();

        releaseFirstStop.SetResult();
        await Task.WhenAll(firstStopping, starting, stopping).WaitAsync(Timeout);
        consumer.Started.ShouldBeFalse();
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        consumer.StartCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
    }

    // The last of the two calls decides both whether the consumer is started and whether the next connection starts it
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task StartAsync_ShouldLetConnectionsStartConsumer_OnlyIfStopAsyncCalledAtSameTimeComesBefore()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        Stopwatch stopwatch = Stopwatch.StartNew();
        bool isTimeElapsed = false;

        // Evaluated once for both threads, for them to make the same number of calls. Synchronizing them is slow on a busy machine.
        using Barrier barrier = new(2, _ => isTimeElapsed = stopwatch.Elapsed > TimeSpan.FromSeconds(1));
        int inconsistentCount = 0;

        // A dedicated thread for each call, for them to be made at the same time
        Task stopping = Task.Factory.StartNew(
            () => CallRepeatedly(() => consumer.StopAsync()),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Task starting = Task.Factory.StartNew(
            () => CallRepeatedly(() => consumer.StartAsync()),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        await Task.WhenAll(stopping, starting).WaitAsync(Timeout);

        inconsistentCount.ShouldBe(0);

        void CallRepeatedly(Func<ValueTask> call)
        {
            for (int i = 0; i < 10_000 && !isTimeElapsed; i++)
            {
                barrier.SignalAndWait();
                call.Invoke().AsTask().Wait();
                barrier.SignalAndWait();

                if (consumer.Started == client.ConsumerState.IsKeptStopped)
                    Interlocked.Increment(ref inconsistentCount);
            }
        }
    }

    // The connection monitor of MQTT starts the consumer: it must go on monitoring for the subscriber to complete, e.g. if it's publishing
    [Fact]
    public async Task StopAsync_ShouldNotBlockStartByConnection_WhileWaitingForProcessing()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        Task stopping = consumer.StopAsync().AsTask();
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        await consumer.StartWhenConnectedAsync().AsTask().WaitAsync(Timeout / 2);
        stopping.IsCompleted.ShouldBeFalse();

        releaseDrain.SetResult();
        await stopping.WaitAsync(Timeout);
        consumer.Started.ShouldBeFalse();
        consumer.StartCalls.ShouldBe(1);
    }

    // The start by the connection comes before the StopAsync, but gets the semaphore only afterward
    [Fact]
    public async Task StopAsync_ShouldKeepConsumerStopped_WhenStartByConnectionIsAlreadyWaiting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StopCalls == 1);

        Task starting = consumer.StartWhenConnectedAsync().AsTask();
        Task stopping = consumer.StopAsync().AsTask();
        starting.IsCompleted.ShouldBeFalse();
        releaseStop.SetResult();
        await Task.WhenAll(starting, stopping).WaitAsync(Timeout);
        await Task.Delay(SettleDelay);

        consumer.Started.ShouldBeFalse();
        consumer.StartCalls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldStartConsumer_WhenEarlierStartAndStopAreStillWaiting(bool isRestartedBeforeDisconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseFirstStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseFirstStop.Task;
        List<Task> calls = [consumer.StopAsync().AsTask()];
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        consumer.DrainGate = Task.CompletedTask;

        void RestartAndStop()
        {
            calls.Add(consumer.StartAsync().AsTask());
            calls.Add(consumer.StopAsync().AsTask());
        }

        if (isRestartedBeforeDisconnect)
            RestartAndStop();

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        if (!isRestartedBeforeDisconnect)
            RestartAndStop();

        calls.Add(client.ConnectAsync().AsTask());
        client.Status.ShouldBe(ClientStatus.Initialized);

        releaseFirstStop.SetResult();
        await Task.WhenAll(calls).WaitAsync(Timeout);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrowWithoutStartingConsumer_WhenClientIsDisconnectedWhileWaitingForEarlierStop()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        Task stopping = consumer.StopAsync().AsTask();
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        consumer.DrainGate = Task.CompletedTask;
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        Task connecting = client.ConnectAsync().AsTask();
        client.Status.ShouldBe(ClientStatus.Initialized);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        releaseDrain.SetResult();
        await stopping.WaitAsync(Timeout);
        AggregateException exception = await Should.ThrowAsync<AggregateException>(connecting.WaitAsync(Timeout));

        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>()
            .Message.ShouldBe("The underlying client is not connected.");
        client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StartCalls.ShouldBe(1);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    // The client is disconnected before the consumer handles its Initialized event
    [Fact]
    public async Task ConnectAsync_ShouldNotReportStarted_WhenClientIsDisconnectedMeanwhile()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        client.Initialized.AddHandler(async _ => await client.DisconnectAsync().AsTask().WaitAsync(Timeout));
        using TestConsumer consumer = CreateConsumer(client);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task RequestReconnect_ShouldNotWaitForNewerProcessing_WhenConsumerIsStartedMeanwhile()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseNewerProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainCoreCallback = () =>
        {
            consumer.DrainCoreCallback = null;
            Task restarting = Task.Run(async () =>
            {
                await consumer.StopAsync(false);
                await consumer.StartAsync();
            });
            restarting.Wait(Timeout).ShouldBeTrue();
            consumer.DrainGate = releaseNewerProcessing.Task;
        };

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        // The request didn't end only because the wait timed out
        consumer.PendingDrains.ShouldBe(1);
        consumer.StartCalls.ShouldBe(2);
        client.DisconnectCalls.ShouldBe(0);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        releaseNewerProcessing.SetResult();
    }

    [Fact]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is under test")]
    public async Task Dispose_ShouldPreventStartByConnection()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        consumer.Dispose();
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StartCalls.ShouldBe(1);
    }

    // E.g. stopped by the host, or because the connection is lost while disposing
    [Fact]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is under test")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The access after the disposal is under test")]
    public async Task Dispose_ShouldAllowStopButNotStart()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        consumer.Dispose();
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await Should.ThrowAsync<ObjectDisposedException>(() => consumer.StartAsync().AsTask().WaitAsync(Timeout));

        consumer.StartCalls.ShouldBe(1);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is under test")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The access after the disposal is under test")]
    public async Task Dispose_ShouldPreventStartAlreadyWaiting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;

        Task stopping = consumer.StopAsync().AsTask();
        await WaitUntilAsync(() => consumer.StopCalls == 1);
        Task disposing = Task.Factory.StartNew(
            consumer.Dispose,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        await Task.Delay(SettleDelay);
        Task starting = consumer.StartAsync().AsTask();
        starting.IsCompleted.ShouldBeFalse();
        releaseStop.SetResult();

        await Should.ThrowAsync<ObjectDisposedException>(() => starting.WaitAsync(Timeout));
        await Task.WhenAll(stopping, disposing).WaitAsync(Timeout);
        consumer.StartCalls.ShouldBe(1);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }
}
