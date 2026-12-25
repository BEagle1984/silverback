// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Testing;

public partial class MqttTestingHelperTests
{
    [Fact]
    public async Task GetProducer_ShouldReturnConnectedProducer()
    {
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        IProducer producer = helper.GetProducer(client => client
            .ConnectViaTcp("server")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("custom/topic")));
        await producer.ProduceAsync(new TestEventOne()).AsTask().WaitAsync(TestTimeout);

        producer.EndpointConfiguration.RawName.ShouldBe("custom/topic");
        helper.GetMessages("custom/topic").ShouldHaveSingleItem();
    }

    [Fact]
    public void GetProducer_ShouldThrow_WhenMqttIsNotRegistered()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .UseMockedMqtt());
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        Action act = () => helper.GetProducer(client => client
            .ConnectViaTcp("server")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic")));

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The MqttClientsInitializer is not initialized.");
    }

    [Theory]
    [InlineData("named", "named/concrete")]
    [InlineData("raw1,raw2", "raw1")]
    [InlineData("raw2", "raw2")]
    [InlineData("$share/group/shared", "shared")]
    [InlineData("shared", "shared")]
    [InlineData("$share/other/shared", "shared")]
    [InlineData("wildcard/a", "wildcard/a")]
    [InlineData("sensors/a", "sensors/a")]
    [InlineData("$share/group/devices/a", "devices/a")]
    public async Task GetProducerForEndpoint_ShouldProduceToTopicSubscribedByConsumerEndpoint(string endpointName, string expectedTopic)
    {
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpointsToResolve);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        IProducer producer = helper.GetProducerForEndpoint(endpointName);
        await producer.ProduceAsync(new TestEventOne()).AsTask().WaitAsync(TestTimeout);

        producer.EndpointConfiguration.RawName.ShouldBe(expectedTopic);
        helper.GetMessages(expectedTopic).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("only-wildcards", "Cannot produce to the endpoint 'only-wildcards")]
    [InlineData("x/+", "Cannot produce to the endpoint 'only-wildcards")]
    [InlineData("y/#", "Cannot produce to the endpoint 'y/#")]
    [InlineData("wildcard/#", "Cannot produce to 'wildcard/#', since it is a wildcard topic filter.")]
    public void GetProducerForEndpoint_ShouldThrow_WhenNoConcreteTopicCanBeResolved(string endpointName, string expectedMessagePrefix)
    {
        using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpointsToResolve);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        Action act = () => helper.GetProducerForEndpoint(endpointName);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldStartWith(expectedMessagePrefix);
    }

    [Fact]
    public void GetProducerForEndpoint_ShouldThrow_WhenNoConsumerEndpointMatches()
    {
        using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpointsToResolve);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        Action act = () => helper.GetProducerForEndpoint("unknown/topic");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("No producer and no consumer found for endpoint 'unknown/topic'.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetProducerForEndpoint_ShouldMirrorConsumerClientConfiguration(bool useWebSocket, bool useTls)
    {
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(clients => clients
            .AddClient(client =>
            {
                if (useWebSocket)
                    client.ConnectViaWebSocket("ws://server/mqtt");
                else
                    client.ConnectViaTcp("server", 1883);

                if (useTls)
                    client.EnableTls();

                client
                    .WithClientId("consumer")
                    .UseProtocolVersion(MqttProtocolVersion.V311)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom("topic")
                        .WithExactlyOnceQoS());
            }));
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        MqttProducer producer = helper.GetProducerForEndpoint("topic").ShouldBeOfType<MqttProducer>();
        await producer.ProduceAsync(new TestEventOne()).AsTask().WaitAsync(TestTimeout);

        producer.Configuration.ClientId.ShouldNotBe("consumer");
        producer.Configuration.ProtocolVersion.ShouldBe(MqttProtocolVersion.V311);
        producer.Configuration.Channel.ShouldNotBeNull().Tls.UseTls.ShouldBe(useTls);
        producer.EndpointConfiguration.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.ExactlyOnce);

        if (useWebSocket)
            producer.Configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>().Uri.ShouldBe("ws://server/mqtt");
        else
            producer.Configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>().RemoteEndpoint.ShouldBe(new DnsEndPoint("server", 1883));

        helper.GetMessages("topic").ShouldHaveSingleItem();
    }

    private static void ConfigureEndpointsToResolve(MqttClientsConfigurationBuilder clients) => clients
        .ConnectViaTcp("server")
        .AddClient(client => client
            .WithClientId("consumer")
            .Consume("named", endpoint => endpoint.ConsumeFrom("named/+", "named/concrete"))
            .Consume(endpoint => endpoint.ConsumeFrom("raw1", "raw2"))
            .Consume(endpoint => endpoint.ConsumeFrom("$share/group/shared"))
            .Consume(endpoint => endpoint.ConsumeFrom("wildcard/+"))
            .Consume("sensors/a", endpoint => endpoint.ConsumeFrom("sensors/+"))
            .Consume("$share/group/devices/a", endpoint => endpoint.ConsumeFrom("devices/+"))
            .Consume("only-wildcards", endpoint => endpoint.ConsumeFrom("x/+"))
            .Consume("y/#", endpoint => endpoint.ConsumeFrom("y/+")));
}
