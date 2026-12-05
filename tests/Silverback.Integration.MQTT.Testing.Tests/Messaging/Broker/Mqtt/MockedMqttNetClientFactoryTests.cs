// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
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
    public async Task CreateClient_ShouldReturnMockedClientReportingDisconnectPackets()
    {
        IMockedMqttOptions options = Substitute.For<IMockedMqttOptions>();
        options.ConnectionDelay.Returns(TimeSpan.Zero);
        IDisconnectPacketReportingMqttNetClientFactory factory = new MockedMqttNetClientFactory(Substitute.For<IInMemoryMqttBroker>(), options);
        TaskCompletionSource<MqttDisconnectPacket> reportedPacket = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using IMqttClient client = factory.CreateClient(packet => reportedPacket.TrySetResult(packet));
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithClientId("client")
                .WithTcpServer("server")
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .Build());
        client.ShouldBeOfType<MockedMqttClient>().OnSessionTakenOver();

        MqttDisconnectPacket disconnectPacket = await reportedPacket.Task.WaitAsync(TimeSpan.FromSeconds(5));
        disconnectPacket.ReasonCode.ShouldBe(MqttDisconnectReasonCode.SessionTakenOver);
    }

    [Fact]
    public void CreateClient_ShouldUseClientOfSubclass_WhenSubclassReimplementsInterface()
    {
        IMqttClient customClient = Substitute.For<IMqttClient>();
        IDisconnectPacketReportingMqttNetClientFactory factory = new CustomMockedMqttNetClientFactory(customClient);

        IMqttClient client = factory.CreateClient(_ => { });

        client.ShouldBeSameAs(customClient);
    }

    [Fact]
    public void CreateClient_ShouldReturnNewClientEachTime()
    {
        MockedMqttNetClientFactory factory = new(Substitute.For<IInMemoryMqttBroker>(), Substitute.For<IMockedMqttOptions>());

        using IMqttClient client1 = factory.CreateClient();
        using IMqttClient client2 = factory.CreateClient();

        client1.ShouldNotBeSameAs(client2);
    }

    private sealed class CustomMockedMqttNetClientFactory : MockedMqttNetClientFactory, IMqttNetClientFactory
    {
        private readonly IMqttClient _client;

        public CustomMockedMqttNetClientFactory(IMqttClient client)
            : base(Substitute.For<IInMemoryMqttBroker>(), Substitute.For<IMockedMqttOptions>())
        {
            _client = client;
        }

        public new IMqttClient CreateClient() => _client;
    }
}
