// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Sequences;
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

    [Fact]
    public async Task Initialize_ShouldThrowNamingClientAndEndpoints_WhenConfigurationIsNotValid()
    {
        IServiceProvider serviceProvider = GetServiceProvider(clients => clients
            .ConnectViaTcp("test")
            .AddClient(
                "client1",
                client => client
                    .Consume(endpoint => endpoint.ConsumeFrom("topic1"))
                    .Produce<TestEventOne>("friendly", endpoint => endpoint.ProduceTo("topic2"))
                    .LimitBackpressure(0)));

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldBe(
            "Invalid configuration for client 'client1' (endpoints: friendly (topic2), topic1). " +
            "BackpressureLimit must be greater than or equal to 1.");
    }

    // An exception thrown by the shared builder would only be logged, and the clients wouldn't be created
    [Theory]
    [InlineData("timeout")]
    [InlineData("keep alive")]
    [InlineData("topic alias")]
    [InlineData("packet size")]
    [InlineData("unacknowledged publications")]
    [InlineData("session expiration")]
    public async Task Initialize_ShouldThrow_WhenSharedSettingIsNotValid(string setting)
    {
        IServiceProvider serviceProvider = GetServiceProvider(clients => _ = setting switch
        {
            "timeout" => AddClient(clients).WithTimeout(TimeSpan.FromSeconds(-1)),
            "keep alive" => AddClient(clients).SendKeepAlive(TimeSpan.FromSeconds(-1)),
            "topic alias" => AddClient(clients).LimitTopicAlias(-1),
            "packet size" => AddClient(clients).LimitPacketSize(-1),
            "unacknowledged publications" => AddClient(clients).LimitUnacknowledgedPublications(-1),
            _ => AddClient(clients).WithSessionExpiration(TimeSpan.FromSeconds(-1))
        });

        await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        static MqttClientsConfigurationBuilder AddClient(MqttClientsConfigurationBuilder clients) => clients
            .ConnectViaTcp("test")
            .AddClient("client1", client => client.Consume(endpoint => endpoint.ConsumeFrom("topic1")));
    }

    [Fact]
    public async Task Initialize_ShouldThrowNamingSharedConfiguration_WhenSharedLimitIsOutOfRange()
    {
        IServiceProvider serviceProvider = GetServiceProvider(clients => clients
            .ConnectViaTcp("test")
            .LimitPacketSize(0)
            .AddClient("client1", client => client.Consume(endpoint => endpoint.ConsumeFrom("topic1"))));

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldBe(
            "Invalid configuration shared by the MQTT clients. " +
            "The value must be between 1 and 4294967295. (Parameter 'maximumPacketSize')");
        exception.InnerException.ShouldBeOfType<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("scheme", "Unexpected scheme in uri.")]
    [InlineData("relative uri", "The URI must be absolute. (Parameter 'serverUri')")]
    [InlineData("web socket", "Value cannot be empty. (Parameter 'uri')")]
    [InlineData("last will topic", "Value cannot be empty. (Parameter 'topic')")]
    public async Task Initialize_ShouldThrowNamingSharedConfiguration_WhenSharedArgumentIsNotValid(string setting, string expectedMessage)
    {
        IServiceProvider serviceProvider = GetServiceProvider(clients =>
        {
            clients
                .ConnectViaTcp("test")
                .AddClient("client1", client => client.Consume(endpoint => endpoint.ConsumeFrom("topic1")));

            _ = setting switch
            {
                "scheme" => clients.ConnectTo("http://test:1883"),
                "relative uri" => clients.ConnectTo(new Uri("test", UriKind.RelativeOrAbsolute)),
                "web socket" => clients.ConnectViaWebSocket(""),
                _ => clients.SendLastWillMessage<TestEventOne>(lastWill => lastWill.ProduceTo(""))
            };
        });

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldBe($"Invalid configuration shared by the MQTT clients. {expectedMessage}");
        exception.InnerException.ShouldBeOfType<ArgumentException>();
    }

    [Fact]
    public async Task Initialize_ShouldThrowOriginalException_WhenSharedActionThrowsOtherThanArgumentException()
    {
        InvalidOperationException originalException = new("test");
        IServiceProvider serviceProvider = GetServiceProvider(clients => clients
            .ConnectViaTcp("test")
            .SendLastWillMessage<TestEventOne>(_ => throw originalException)
            .AddClient("client1", client => client.Consume(endpoint => endpoint.ConsumeFrom("topic1"))));

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.ShouldBeSameAs(originalException);
    }

    [Fact]
    public async Task Initialize_ShouldThrow_WhenCustomSequenceReaderHandlesRawMessages()
    {
        IServiceProvider serviceProvider = GetServiceProvider(
            clients => clients
                .ConnectViaTcp("test")
                .AddClient("client1", client => client.Consume(endpoint => endpoint.ConsumeFrom("topic1"))),
            CreateSequenceReader(true));

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldContain(
            "handles the raw messages, which isn't supported by the MQTT consumers, even if it ignores their messages.");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Initialize_ShouldNotThrow_WhenCustomSequenceReaderIsNotUsedForRawMessages(bool isConsuming, bool handlesRawMessages)
    {
        IServiceProvider serviceProvider = GetServiceProvider(
            clients => clients
                .ConnectViaTcp("test")
                .AddClient(
                    "client1",
                    client =>
                    {
                        if (isConsuming)
                            client.Consume(endpoint => endpoint.ConsumeFrom("topic1"));
                        else
                            client.Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"));
                    }),
            CreateSequenceReader(handlesRawMessages));

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        serviceProvider.GetRequiredService<ConsumerCollection>().Count.ShouldBe(isConsuming ? 1 : 0);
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

    private static ISequenceReader CreateSequenceReader(bool handlesRawMessages)
    {
        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.HandlesRawMessages.Returns(handlesRawMessages);
        return sequenceReader;
    }

    private static IServiceProvider GetServiceProvider(
        Action<MqttClientsConfigurationBuilder> configureClients,
        ISequenceReader? sequenceReader = null) =>
        ServiceProviderHelper.GetScopedServiceProvider(services =>
        {
            services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(broker => broker.AddMqtt())
                .AddMqttClients(configureClients);

            if (sequenceReader != null)
                services.AddSingleton(sequenceReader);
        });
}
