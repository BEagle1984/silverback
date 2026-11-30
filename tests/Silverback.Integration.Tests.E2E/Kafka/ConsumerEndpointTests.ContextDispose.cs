// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ConsumerEndpointTests
{
    [Fact]
    public async Task ConsumerEndpoint_ShouldDisposeScopedServices()
    {
        TestingCollection<ScopedService> scopedServices = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddScoped<ScopedService>()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne, ScopedService>(HandleMessage));

        void HandleMessage(TestEventOne message, ScopedService scopedService) => scopedServices.Add(scopedService);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 5; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        // The scope is disposed right after the commit, which is what the helper awaits
        await AsyncTestingUtil.WaitAsync(() => scopedServices.All(service => service.Disposed));

        scopedServices.Count.ShouldBe(5);
        scopedServices.ShouldAllBe(service => service.Disposed);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldDisposeScopedServices_WhenBatchProcessing()
    {
        TestingCollection<ScopedService> scopedServices = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddScoped<ScopedService>()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(2))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, ScopedService>(HandleMessageAsync));

        async ValueTask HandleMessageAsync(IAsyncEnumerable<TestEventOne> messages, ScopedService scopedService)
        {
            await messages.ToListAsync();
            scopedServices.Add(scopedService);

            // Ensure the service is not prematurely disposed
            if (scopedService.Disposed)
                throw new InvalidOperationException("Service is disposed.");
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 6; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        // The scope is disposed right after the commit, which is what the helper awaits
        await AsyncTestingUtil.WaitAsync(() => scopedServices.All(service => service.Disposed));

        scopedServices.Count.ShouldBe(3);
        scopedServices.ShouldAllBe(service => service.Disposed);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldDisposeScopedServices_WhenBatchProcessingWithTimeout()
    {
        TestingCollection<ScopedService> scopedServices = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddScoped<ScopedService>()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(5, TimeSpan.FromMilliseconds(100)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, ScopedService>(HandleMessageAsync));

        async ValueTask HandleMessageAsync(IAsyncEnumerable<TestEventOne> messages, ScopedService scopedService)
        {
            await messages.ToListAsync();
            scopedServices.Add(scopedService);

            // Ensure the service is not prematurely disposed
            if (scopedService.Disposed)
                throw new InvalidOperationException("Service is disposed.");
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= 3; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        // The scope is disposed right after the commit, which is what the helper awaits
        await AsyncTestingUtil.WaitAsync(() => scopedServices.All(service => service.Disposed));

        // On a slow agent the timeout can split the messages into several batches
        scopedServices.ShouldNotBeEmpty();
        scopedServices.ShouldAllBe(service => service.Disposed);
    }

    private class ScopedService : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
