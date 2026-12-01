// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Silverback.Configuration;
using Silverback.Lock;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Tests.Logging;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Configuration;

public class BrokerOptionsBuilderTests
{
    [Fact]
    public void RetryOnConnectionFailure_ShouldEnableRetryAndKeepDefaultInterval_WhenIntervalIsNotSpecified()
    {
        ServiceCollection serviceCollection = [];

        serviceCollection
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.RetryOnConnectionFailure());

        BrokerClientConnectionOptions? connectionOptions = serviceCollection.GetSingletonServiceInstance<BrokerClientConnectionOptions>();
        connectionOptions.ShouldNotBeNull();
        connectionOptions.RetryOnFailure.ShouldBeTrue();
        connectionOptions.RetryInterval.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void RetryOnConnectionFailure_ShouldEnableRetryAndSetInterval()
    {
        ServiceCollection serviceCollection = [];

        serviceCollection
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.RetryOnConnectionFailure(TimeSpan.FromSeconds(42)));

        BrokerClientConnectionOptions? connectionOptions = serviceCollection.GetSingletonServiceInstance<BrokerClientConnectionOptions>();
        connectionOptions.ShouldNotBeNull();
        connectionOptions.RetryOnFailure.ShouldBeTrue();
        connectionOptions.RetryInterval.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void ConnectAtStartup_ShouldThrow_WhenNotConnectedToMessageBroker()
    {
        BrokerOptionsBuilder builder = new(new ServiceCollection().AddSilverback());

        Action act = () => builder.ConnectAtStartup();

        Exception exception = act.ShouldThrow<InvalidOperationException>();
        exception.Message.ShouldBe("BrokerClientConnectionOptions not found, WithConnectionTo has not been called.");
    }

    [Fact]
    public void AddOutboxWorker_ShouldAddOutboxWorkerService()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .AddInMemoryLock()
            .WithConnectionToMessageBroker(options => options
                .AddInMemoryOutbox()
                .AddOutboxWorker(worker => worker
                    .ProcessOutbox(outbox => outbox.UseMemory())
                    .WithInterval(TimeSpan.FromSeconds(42)))));

        OutboxWorkerService outboxWorkerService = serviceProvider.GetServices<IHostedService>().OfType<OutboxWorkerService>().Single();
        outboxWorkerService.Settings.Outbox.ShouldBeOfType<InMemoryOutboxSettings>();
        outboxWorkerService.Settings.DistributedLock.ShouldBeOfType<InMemoryLockSettings>();
        outboxWorkerService.Settings.Interval.ShouldBe(TimeSpan.FromSeconds(42));
        outboxWorkerService.OutboxWorker.ShouldBeOfType<OutboxWorker>();
    }

    [Fact]
    public void AddOutboxWorker_ShouldAddOutboxWorkerService_WhenSettingsAreSpecified()
    {
        OutboxWorkerSettings settings = new(new InMemoryOutboxSettings(), null);

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddInMemoryOutbox()
                .AddOutboxWorker(settings)));

        OutboxWorkerService outboxWorkerService = serviceProvider.GetServices<IHostedService>().OfType<OutboxWorkerService>().Single();
        outboxWorkerService.Settings.ShouldBeSameAs(settings);
        outboxWorkerService.OutboxWorker.ShouldBeOfType<OutboxWorker>();
    }
}
