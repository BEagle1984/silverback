// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class BrokerClientsConnectorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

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
    public async Task ConnectAsync_ShouldConnectClientAgain_WhenDisconnectFailedAfterInitializedHandlerFailed()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddTransient(_ => Substitute.For<IHostApplicationLifetime>())
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.ManuallyConnect()));

        await using TestBrokerClient client = new();
        int initializedCount = 0;
        int disconnectingCount = 0;

        client.Initialized.AddHandler(_ => Interlocked.Increment(ref initializedCount) == 2
            ? throw new InvalidOperationException("Initialized handler failed.")
            : ValueTask.CompletedTask);

        client.Disconnecting.AddHandler(_ => Interlocked.Increment(ref disconnectingCount) == 2
            ? throw new NotSupportedException("Disconnecting handler failed.")
            : ValueTask.CompletedTask);

        serviceProvider.GetRequiredService<BrokerClientCollection>().Add(client);
        IBrokerClientsConnector connector = serviceProvider.GetRequiredService<IBrokerClientsConnector>();
        await connector.ConnectAsync();
        await client.DisconnectAsync();
        await connector.ConnectAsync();

        client.Status.ShouldBe(ClientStatus.Initialized);

        await connector.ConnectAsync();

        client.ConnectCount.ShouldBe(3);
        client.DisconnectCount.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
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
    public async Task ConnectAsync_ShouldNotConnectDisconnectedClientWhileRetrying_IfConsumerIsStopped(bool isConsumerStopped)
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
        client.Status.ShouldBe(isConsumerStopped ? ClientStatus.Disconnected : ClientStatus.Initialized);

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

        protected override ValueTask ConnectCoreAsync()
        {
            Interlocked.Increment(ref _connectCount);

            return ValueTask.CompletedTask;
        }

        protected override ValueTask DisconnectCoreAsync()
        {
            Interlocked.Increment(ref _disconnectCount);

            return ValueTask.CompletedTask;
        }
    }
}
