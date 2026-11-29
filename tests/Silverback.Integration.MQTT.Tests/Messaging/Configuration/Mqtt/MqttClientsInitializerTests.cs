// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Logging;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public class MqttClientsInitializerTests
{
    [Fact]
    public async Task Initialize_ShouldCreateSharedClientAndConsumerAndOneProducerPerEndpoint()
    {
        IServiceProvider serviceProvider = GetServiceProvider(clients => clients
            .ConnectViaTcp("test")
            .AddClient(
                "client1",
                client => client
                    .Consume(endpoint => endpoint.ConsumeFrom("topic1"))
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic2"))
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("topic3"))));

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        IBrokerClient client = serviceProvider.GetRequiredService<BrokerClientCollection>().ShouldHaveSingleItem();
        client.Name.ShouldBe("client1");
        ProducerCollection producers = serviceProvider.GetRequiredService<ProducerCollection>();
        producers.Cast<MqttProducer>().Select(producer => producer.Name).ShouldBe(["client1-1", "client1-2"], ignoreOrder: true);
        MqttProducer producer2 = producers.GetProducerForEndpoint("topic2").ShouldBeOfType<MqttProducer>();
        producer2.Client.ShouldBeSameAs(client);
        producer2.Configuration.ConsumerEndpoints.ShouldBeEmpty();
        producer2.Configuration.ProducerEndpoints.ShouldHaveSingleItem().RawName.ShouldBe("topic2");
        MqttProducer producer3 = producers.GetProducerForEndpoint("topic3").ShouldBeOfType<MqttProducer>();
        producer3.Client.ShouldBeSameAs(client);
        producer3.Configuration.ProducerEndpoints.ShouldHaveSingleItem().RawName.ShouldBe("topic3");
        MqttConsumer consumer = serviceProvider.GetRequiredService<ConsumerCollection>()["client1"].ShouldBeOfType<MqttConsumer>();
        consumer.Client.ShouldBeSameAs(client);
        consumer.Configuration.ProducerEndpoints.ShouldBeEmpty();
        consumer.Configuration.ConsumerEndpoints.ShouldHaveSingleItem().RawName.ShouldBe("topic1");
    }

    [Fact]
    public async Task Initialize_ShouldNotCreateConsumer_WhenNoConsumerEndpointIsConfigured()
    {
        IServiceProvider serviceProvider = GetServiceProvider(clients => clients
            .ConnectViaTcp("test")
            .AddClient("client1", client => client.Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"))));

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        serviceProvider.GetRequiredService<BrokerClientCollection>().ShouldHaveSingleItem().Name.ShouldBe("client1");
        serviceProvider.GetRequiredService<ProducerCollection>().ShouldHaveSingleItem().Name.ShouldBe("client1");
        serviceProvider.GetRequiredService<ConsumerCollection>().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InitializeProducers_ShouldCreateClientAndProducer(bool routing)
    {
        IServiceProvider serviceProvider = GetServiceProvider(_ =>
        {
        });
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(serviceProvider)
            .ConnectViaTcp("test")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"))
            .Build();

        IReadOnlyCollection<MqttProducer> producers = serviceProvider.GetRequiredService<MqttClientsInitializer>()
            .InitializeProducers("producer1", configuration, routing);

        MqttProducer producer = producers.ShouldHaveSingleItem();
        producer.Name.ShouldBe("producer1");
        producer.EndpointConfiguration.RawName.ShouldBe("topic1");
        serviceProvider.GetRequiredService<BrokerClientCollection>()["producer1"].ShouldBeSameAs(producer.Client);
        ProducerCollection producerCollection = serviceProvider.GetRequiredService<ProducerCollection>();
        producerCollection.GetProducerForEndpoint("topic1").ShouldBeSameAs(producer);
        producerCollection.GetProducersForMessage(typeof(TestEventOne)).Count.ShouldBe(routing ? 1 : 0);
        serviceProvider.GetRequiredService<ConsumerCollection>().ShouldBeEmpty();
    }

    private static IServiceProvider GetServiceProvider(Action<MqttClientsConfigurationBuilder> configureClients) =>
        ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(broker => broker.AddMqtt())
            .AddMqttClients(configureClients));
}
