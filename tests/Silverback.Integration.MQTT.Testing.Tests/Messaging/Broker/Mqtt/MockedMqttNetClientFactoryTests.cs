// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using MQTTnet;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Broker.Mqtt;

public class MockedMqttNetClientFactoryTests
{
    [Fact]
    public async Task CreateClient_ShouldReturnMockedClientConnectingToInMemoryBroker()
    {
        IInMemoryMqttBroker broker = Substitute.For<IInMemoryMqttBroker>();
        IMockedMqttOptions options = Substitute.For<IMockedMqttOptions>();
        options.ConnectionDelay.Returns(TimeSpan.Zero);
        MockedMqttNetClientFactory factory = new(broker, options);

        using IMqttClient client = factory.CreateClient();
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithClientId("client")
                .WithTcpServer("server")
                .Build());

        MockedMqttClient mockedClient = client.ShouldBeOfType<MockedMqttClient>();
        broker.Received(1).Connect(mockedClient);
        _ = options.Received().ConnectionDelay;
    }

    [Fact]
    public void CreateClient_ShouldReturnNewClientEachTime()
    {
        MockedMqttNetClientFactory factory = new(Substitute.For<IInMemoryMqttBroker>(), Substitute.For<IMockedMqttOptions>());

        using IMqttClient client1 = factory.CreateClient();
        using IMqttClient client2 = factory.CreateClient();

        client1.ShouldNotBeSameAs(client2);
    }
}
