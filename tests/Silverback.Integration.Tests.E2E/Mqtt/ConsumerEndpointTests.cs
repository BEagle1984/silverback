// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet.Formatter;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class ConsumerEndpointTests : MqttTests
{
    public ConsumerEndpointTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsumeSequentially()
    {
        int receivedMessages = 0;
        int exitedSubscribers = 0;
        bool areOverlapping = false;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        async ValueTask HandleMessage(TestEventOne message)
        {
            if (receivedMessages != exitedSubscribers)
                areOverlapping = true;

            receivedMessages++;

            await Task.Delay(100);

            exitedSubscribers++;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 10; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        areOverlapping.ShouldBeFalse();
        receivedMessages.ShouldBe(10);
        exitedSubscribers.ShouldBe(10);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsume_WhenMultipleClientsSubscribeDifferentTopics()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("client1")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1")))
                .AddClient(client => client
                    .WithClientId("client2")
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("topic2"))))
            .AddIntegrationSpyAndSubscriber());

        IProducer producer1 = Helper.GetProducerForEndpoint("topic1");
        IProducer producer2 = Helper.GetProducerForEndpoint("topic2");

        for (int i = 1; i <= 5; i++)
        {
            await producer1.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
            await producer2.ProduceAsync(new TestEventTwo { ContentEventTwo = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(10);

        IInboundEnvelope<TestEventOne>[] eventOneEnvelopes = [.. Helper.Spy.InboundEnvelopes.OfType<IInboundEnvelope<TestEventOne>>()];
        IInboundEnvelope<TestEventTwo>[] eventTwoEnvelopes = [.. Helper.Spy.InboundEnvelopes.OfType<IInboundEnvelope<TestEventTwo>>()];

        eventOneEnvelopes.Length.ShouldBe(5);
        eventOneEnvelopes.Select(envelope => envelope.Endpoint.RawName).ShouldAllBe(rawName => rawName == "topic1");
        eventOneEnvelopes.Select(envelope => envelope.Message?.ContentEventOne).ShouldBe(["1", "2", "3", "4", "5"], true);
        eventTwoEnvelopes.Length.ShouldBe(5);
        eventTwoEnvelopes.Select(envelope => envelope.Endpoint.RawName).ShouldAllBe(rawName => rawName == "topic2");
        eventTwoEnvelopes.Select(envelope => envelope.Message?.ContentEventTwo).ShouldBe(["1", "2", "3", "4", "5"], true);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsume_WhenSingleClientSubscribesMultipleTopics()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("client1")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1"))
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("topic2"))))
            .AddIntegrationSpyAndSubscriber());

        IProducer producer1 = Helper.GetProducerForEndpoint("topic1");
        IProducer producer2 = Helper.GetProducerForEndpoint("topic2");

        for (int i = 1; i <= 5; i++)
        {
            await producer1.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
            await producer2.ProduceAsync(new TestEventTwo { ContentEventTwo = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(10);

        IInboundEnvelope<TestEventOne>[] eventOneEnvelopes = [.. Helper.Spy.InboundEnvelopes.OfType<IInboundEnvelope<TestEventOne>>()];
        IInboundEnvelope<TestEventTwo>[] eventTwoEnvelopes = [.. Helper.Spy.InboundEnvelopes.OfType<IInboundEnvelope<TestEventTwo>>()];

        eventOneEnvelopes.Length.ShouldBe(5);
        eventOneEnvelopes.Select(envelope => envelope.Endpoint.RawName).ShouldAllBe(rawName => rawName == "topic1");
        eventOneEnvelopes.Select(envelope => envelope.Message?.ContentEventOne).ShouldBe(["1", "2", "3", "4", "5"]);
        eventTwoEnvelopes.Length.ShouldBe(5);
        eventTwoEnvelopes.Select(envelope => envelope.Endpoint.RawName).ShouldAllBe(rawName => rawName == "topic2");
        eventTwoEnvelopes.Select(envelope => envelope.Message?.ContentEventTwo).ShouldBe(["1", "2", "3", "4", "5"]);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsumeTwice_WhenMultipleClientsSubscribeTheSameTopic()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("client1")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))
                .AddClient(client => client
                    .WithClientId("client2")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        MqttConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<MqttConsumer>()];
        consumers.Length.ShouldBe(2);

        IInboundEnvelope<TestEventOne>[] inboundEnvelopes = [.. Helper.Spy.InboundEnvelopes.OfType<IInboundEnvelope<TestEventOne>>()];
        inboundEnvelopes.Length.ShouldBe(10);

        IInboundEnvelope<TestEventOne>[] consumer1Envelopes = [.. inboundEnvelopes.Where(envelope => envelope.Consumer == consumers[0])];
        IInboundEnvelope<TestEventOne>[] consumer2Envelopes = [.. inboundEnvelopes.Where(envelope => envelope.Consumer == consumers[1])];

        consumer1Envelopes.Select(envelope => envelope.Message?.ContentEventOne).ShouldBe(["1", "2", "3", "4", "5"]);
        consumer2Envelopes.Select(envelope => envelope.Message?.ContentEventOne).ShouldBe(["1", "2", "3", "4", "5"]);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsume_WhenMultipleClientsSubscribeTheSameTopicsUsingSharedSession()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("client1")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("$share/group1/topic1"))
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("$share/group1/topic2")))
                .AddClient(client => client
                    .WithClientId("client2")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("$share/group1/topic1"))
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("$share/group1/topic2")))
                .AddClient(client => client
                    .WithClientId("client3")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("$share/group2/topic1"))
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("$share/group2/topic2")))
                .AddClient(client => client
                    .WithClientId("client4")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1"))
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("topic2"))))
            .AddIntegrationSpyAndSubscriber());

        IProducer producer1 = Helper.GetProducerForEndpoint("topic1");
        IProducer producer2 = Helper.GetProducerForEndpoint("topic2");

        for (int i = 1; i <= 5; i++)
        {
            await producer1.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
            await producer2.ProduceAsync(new TestEventTwo { ContentEventTwo = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        MqttConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<MqttConsumer>()];
        consumers.Length.ShouldBe(4);

        IInboundEnvelope<TestEventOne>[] envelopesOne = [.. Helper.Spy.InboundEnvelopes.OfType<IInboundEnvelope<TestEventOne>>()];
        envelopesOne.Length.ShouldBe(15);

        IInboundEnvelope<TestEventOne>[] envelopesOneClient1 =
        [
            .. envelopesOne.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client1")
        ];
        IInboundEnvelope<TestEventOne>[] envelopesOneClient2 =
        [
            .. envelopesOne.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client2")
        ];
        IInboundEnvelope<TestEventOne>[] envelopesOneClient3 =
        [
            .. envelopesOne.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client3")
        ];
        IInboundEnvelope<TestEventOne>[] envelopesOneClient4 =
        [
            .. envelopesOne.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client4")
        ];

        envelopesOneClient1.ShouldNotBeEmpty();
        envelopesOneClient2.ShouldNotBeEmpty();
        envelopesOneClient1.Union(envelopesOneClient2).Select(envelope => envelope.Message?.ContentEventOne).ShouldBe(["1", "2", "3", "4", "5"], true);
        envelopesOneClient3.Select(envelope => envelope.Message?.ContentEventOne).ShouldBe(["1", "2", "3", "4", "5"]);
        envelopesOneClient4.Select(envelope => envelope.Message?.ContentEventOne).ShouldBe(["1", "2", "3", "4", "5"]);

        IInboundEnvelope<TestEventTwo>[] envelopesTwo = [.. Helper.Spy.InboundEnvelopes.OfType<IInboundEnvelope<TestEventTwo>>()];
        envelopesTwo.Length.ShouldBe(15);

        IInboundEnvelope<TestEventTwo>[] envelopesTwoClient1 =
        [
            .. envelopesTwo.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client1")
        ];
        IInboundEnvelope<TestEventTwo>[] envelopesTwoClient2 =
        [
            .. envelopesTwo.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client2")
        ];
        IInboundEnvelope<TestEventTwo>[] envelopesTwoClient3 =
        [
            .. envelopesTwo.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client3")
        ];
        IInboundEnvelope<TestEventTwo>[] envelopesTwoClient4 =
        [
            .. envelopesTwo.Where(envelope => envelope
                .Consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId == "client4")
        ];

        envelopesTwoClient1.ShouldNotBeEmpty();
        envelopesTwoClient2.ShouldNotBeEmpty();
        envelopesTwoClient1.Union(envelopesTwoClient2).Select(envelope => envelope.Message?.ContentEventTwo).ShouldBe(["1", "2", "3", "4", "5"], true);
        envelopesTwoClient3.Select(envelope => envelope.Message?.ContentEventTwo).ShouldBe(["1", "2", "3", "4", "5"]);
        envelopesTwoClient4.Select(envelope => envelope.Message?.ContentEventTwo).ShouldBe(["1", "2", "3", "4", "5"]);
    }

    [Theory]
    [InlineData(DefaultTopicName)]
    [InlineData($"$share/group1/{DefaultTopicName}")] // Unsubscribed before disconnecting, but not when stopping
    public async Task ConsumerEndpoint_ShouldConsumeAfterStopAndStart(string topicFilter)
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName))
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(topicFilter))))
            .AddIntegrationSpyAndSubscriber());

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);

        await consumer.StopAsync();

        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());

        await Task.Delay(100);

        await consumer.StartAsync();

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(4);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsumePersistentSessionAfterDisconnectAndReconnect()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);

        await consumer.Client.DisconnectAsync();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "3" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "4" });

        await consumer.Client.ConnectAsync();

        await Helper.WaitUntilConnectedAsync();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(4);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldReconnectAndConsume_WhenConnectionIsClosedThroughMockedBroker()
    {
        MockedMqttClient? mockedClient = null;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddIntegrationSpyAndSubscriber()
            .Services
            .AddSingleton(CreateClientFactory));

        // Keeps the client created for the consumer, which is the first one
        IMqttNetClientFactory CreateClientFactory(IServiceProvider serviceProvider)
        {
            IMqttNetClientFactory factory = Substitute.For<IMqttNetClientFactory>();

            factory.CreateClient().Returns(_ =>
            {
                MockedMqttClient client = new(
                    serviceProvider.GetRequiredService<IInMemoryMqttBroker>(),
                    serviceProvider.GetRequiredService<IMockedMqttOptions>());
                mockedClient ??= client;

                return client;
            });

            return factory;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        mockedClient.ShouldNotBeNull();
        mockedClient.Options!.ClientId.ShouldBe(DefaultClientId);
        Host.ServiceProvider.GetRequiredService<IInMemoryMqttBroker>().Disconnect(mockedClient);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(() => Helper.Spy.InboundEnvelopes.Count >= 2);

        mockedClient.IsConnected.ShouldBeTrue();
        Helper.Spy.InboundEnvelopes.Select(envelope => ((TestEventOne)envelope.Message!).ContentEventOne).ShouldBe(["1", "2"]);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsumeUnacknowledgedMessageAgain_WhenPersistentSessionIsResumed()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS()))
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(TestEventOne message)
        {
            if (Interlocked.Increment(ref tryCount) == 1)
                throw new InvalidOperationException("First attempt failed.");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });

        // The failure stops the consumer and disconnects the client without acknowledging the message
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        tryCount.ShouldBe(1);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);

        await consumer.Client.ConnectAsync();

        await Helper.WaitUntilConnectedAsync();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        tryCount.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.Select(envelope => ((TestEventOne)envelope.Message!).ContentEventOne).ShouldBe(["1", "1"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsumeUnacknowledgedMessageAgain_WhenMqtt311PersistentSessionIsResumed()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .UseProtocolVersion(MqttProtocolVersion.V311)
                .AddClient(client => client
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS()))
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(TestEventOne message)
        {
            if (Interlocked.Increment(ref tryCount) == 1)
                throw new InvalidOperationException("First attempt failed.");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });

        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);

        // Like a broker, the session requested without the clean session flag redelivers the unacknowledged message
        await consumer.Client.ConnectAsync();

        await Helper.WaitUntilConnectedAsync();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        tryCount.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.Select(envelope => ((TestEventOne)envelope.Message!).ContentEventOne).ShouldBe(["1", "1"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldNotConsumeUnacknowledgedMessageAgain_WhenSessionExpiresOnDisconnect()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS()))
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .WithSessionExpiration(TimeSpan.Zero)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(TestEventOne message)
        {
            if (Interlocked.Increment(ref tryCount) == 1)
                throw new InvalidOperationException("First attempt failed.");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });

        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);

        // Like a broker, the MQTT 5 session with an expiry interval of 0 ends on disconnect, even without the clean start flag
        await consumer.Client.ConnectAsync();

        await Helper.WaitUntilConnectedAsync();

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        tryCount.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.Select(envelope => ((TestEventOne)envelope.Message!).ContentEventOne).ShouldBe(["1", "2"]);
        Helper.GetClientSession(DefaultClientId).GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task ConsumerEndpoint_ShouldConsume_WhenTopicNameContainsSpecialCharacters()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("e2e-test-1")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("test/+")))
                .AddClient(client => client
                    .WithClientId("e2e-test-2")
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("test/#"))))
            .AddIntegrationSpyAndSubscriber());

        IProducer producer = Helper.GetProducer(client => client
            .ConnectViaTcp("e2e-mqtt-broker")
            .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo("test/some-topic?name")));

        await producer.ProduceAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.OutboundEnvelopes.Count.ShouldBe(1);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
    }
}
