// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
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
}
