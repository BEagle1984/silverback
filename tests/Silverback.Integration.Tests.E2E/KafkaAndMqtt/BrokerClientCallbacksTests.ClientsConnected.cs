// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Testing;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.KafkaAndMqtt;

public partial class BrokerClientCallbacksTests
{
    [Fact]
    public async Task ClientsConnectedCallback_ShouldBeInvokedOnce()
    {
        BrokerClientsConnectedCallback callback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .AddCallback(callback)
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("e2e-client")
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName))
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))));

        IKafkaTestingHelper kafkaTestingHelper = Host.ServiceProvider.GetRequiredService<IKafkaTestingHelper>();
        await kafkaTestingHelper.WaitUntilConnectedAsync();

        callback.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task ClientsConnectedCallback_ShouldInvokeAllRegisteredHandlers()
    {
        BrokerClientsConnectedCallback callback = new();
        OtherBrokerClientsConnectedCallback otherCallback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .AddCallback(callback)
            .AddCallback(otherCallback)
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))));

        IKafkaTestingHelper kafkaTestingHelper = Host.ServiceProvider.GetRequiredService<IKafkaTestingHelper>();
        await kafkaTestingHelper.WaitUntilConnectedAsync();

        callback.CallCount.ShouldBe(1);
        otherCallback.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task ClientsConnectedCallback_ShouldBeAbleToProduceFromWithinTheCallback()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .AddCallback<ProducingBrokerClientsConnectedCallback>()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IKafkaTestingHelper kafkaTestingHelper = Host.ServiceProvider.GetRequiredService<IKafkaTestingHelper>();
        await kafkaTestingHelper.WaitUntilConnectedAsync();
        await kafkaTestingHelper.WaitUntilAllMessagesAreConsumedAsync();

        kafkaTestingHelper.Spy.OutboundEnvelopes.Count.ShouldBe(1);
    }

    private class BrokerClientsConnectedCallback : IBrokerClientsConnectedCallback
    {
        public int CallCount { get; private set; }

        public Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context)
        {
            CallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class OtherBrokerClientsConnectedCallback : BrokerClientsConnectedCallback;

    private sealed class ProducingBrokerClientsConnectedCallback : IBrokerClientsConnectedCallback
    {
        private readonly IPublisher _publisher;

        public ProducingBrokerClientsConnectedCallback(IPublisher publisher)
        {
            _publisher = publisher;
        }

        public Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context)
        {
            TestEventOne message = new();
            return _publisher.PublishAsync(message);
        }
    }
}
