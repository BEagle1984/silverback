// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Tests.Logging;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public class KafkaProducersInitializerTests
{
    [Fact]
    public async Task Initialize_ShouldCreateClientAndProducer()
    {
        IServiceProvider serviceProvider = GetServiceProvider(producer => producer
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1")));

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        IBrokerClient client = serviceProvider.GetRequiredService<BrokerClientCollection>().ShouldHaveSingleItem();
        KafkaProducer producer = serviceProvider.GetRequiredService<ProducerCollection>().GetProducerForEndpoint("topic1")
            .ShouldBeOfType<KafkaProducer>();

        producer.Name.ShouldBe("producer1");
        producer.Client.ShouldBeSameAs(client);
    }

    [Fact]
    public async Task Initialize_ShouldThrowNamingClientAndEndpoints_WhenConfigurationIsNotValid()
    {
        IServiceProvider serviceProvider = GetServiceProvider(producer => producer
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"))
            .Produce<TestEventTwo>("friendly", endpoint => endpoint.ProduceTo("topic2"))
            .DisableDeliveryReports());

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldBe(
            "Invalid configuration for client 'producer1' (endpoints: topic1, friendly (topic2)). " +
            "ThrowIfNotAcknowledged cannot be true when EnableDeliveryReports is false.");
        exception.InnerException.ShouldBeOfType<BrokerConfigurationException>().Message
            .ShouldBe("ThrowIfNotAcknowledged cannot be true when EnableDeliveryReports is false.");
    }

    [Fact]
    public async Task Initialize_ShouldThrowNamingMessageType_WhenTopicIsDynamic()
    {
        IServiceProvider serviceProvider = GetServiceProvider(producer => producer
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo((TestEventOne? _) => "topic1"))
            .DisableDeliveryReports());

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldMatch(@"\(endpoints: dynamic-[0-9a-f]{32} for TestEventOne\)\.");
    }

    [Fact]
    public async Task Initialize_ShouldThrowNamingEndpointOnce_WhenSeveralEndpointsHaveSameName()
    {
        IServiceProvider serviceProvider = GetServiceProvider(producer => producer
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"))
            .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("topic1"))
            .DisableDeliveryReports());

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldContain("(endpoints: topic1).");
    }

    [Fact]
    public async Task Initialize_ShouldThrowNamingClient_WhenNoEndpointIsConfigured()
    {
        IServiceProvider serviceProvider = GetServiceProvider(_ =>
        {
        });

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldBe("Invalid configuration for client 'producer1'. At least one endpoint is required.");
    }

    private static IServiceProvider GetServiceProvider(Action<KafkaProducerConfigurationBuilder> configureProducer) =>
        ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://tests")
                .AddProducer("producer1", configureProducer)));
}
