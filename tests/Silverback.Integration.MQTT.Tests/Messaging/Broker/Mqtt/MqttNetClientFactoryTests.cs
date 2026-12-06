// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class MqttNetClientFactoryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // CONNACK (MQTT 5): session not present, success, no properties
    private static readonly byte[] ConnAckPacket = [0x20, 0x03, 0x00, 0x00, 0x00];

    // DISCONNECT (MQTT 5): session taken over (0x8E), reason string property (0x1F) "Bye"
    private static readonly byte[] DisconnectPacket = [0xE0, 0x08, 0x8E, 0x06, 0x1F, 0x00, 0x03, 0x42, 0x79, 0x65];

    [Fact]
    public void CreateClient_ShouldCreateClient()
    {
        MqttNetClientFactory factory = new(Substitute.For<IMqttNetLogger>());

        IMqttClient client = factory.CreateClient();

        client.ShouldNotBeNull();
    }

    [Fact]
    public async Task CreateClient_ShouldReportDisconnectPacketReceivedFromBroker()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        TaskCompletionSource<MqttDisconnectPacket> reportedPacket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisconnectPacketReportingMqttNetClientFactory factory = new MqttNetClientFactory(Substitute.For<IMqttNetLogger>());
        using IMqttClient client = factory.CreateClient(packet => reportedPacket.TrySetResult(packet));

        Task<MqttClientConnectResult> connectTask = client.ConnectAsync(CreateOptions(listener));
        using TcpClient serverConnection = await listener.AcceptTcpClientAsync().WaitAsync(Timeout);
        NetworkStream stream = serverConnection.GetStream();
        await ReadPacketAsync(stream);
        await stream.WriteAsync(ConnAckPacket);
        await connectTask.WaitAsync(Timeout);

        await stream.WriteAsync(DisconnectPacket);

        MqttDisconnectPacket disconnectPacket = await reportedPacket.Task.WaitAsync(Timeout);
        disconnectPacket.ReasonCode.ShouldBe(MqttDisconnectReasonCode.SessionTakenOver);
        disconnectPacket.ReasonString.ShouldBe("Bye");
    }

    [Fact]
    public async Task CreateClient_ShouldNotReportDisconnectPacketSentByClient()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        bool isPacketReported = false;
        IDisconnectPacketReportingMqttNetClientFactory factory = new MqttNetClientFactory(Substitute.For<IMqttNetLogger>());
        using IMqttClient client = factory.CreateClient(_ => isPacketReported = true);

        Task<MqttClientConnectResult> connectTask = client.ConnectAsync(CreateOptions(listener));
        using TcpClient serverConnection = await listener.AcceptTcpClientAsync().WaitAsync(Timeout);
        NetworkStream stream = serverConnection.GetStream();
        await ReadPacketAsync(stream);
        await stream.WriteAsync(ConnAckPacket);
        await connectTask.WaitAsync(Timeout);

        await client.DisconnectAsync().WaitAsync(Timeout);

        byte packetType = await ReadPacketAsync(stream);
        packetType.ShouldBe((byte)0xE0);
        isPacketReported.ShouldBeFalse();
    }

    [Fact]
    public void CreateClient_ShouldUseClientOfSubclass_WhenSubclassReimplementsInterface()
    {
        IMqttClient customClient = Substitute.For<IMqttClient>();
        IDisconnectPacketReportingMqttNetClientFactory factory = new CustomMqttNetClientFactory(customClient);

        IMqttClient client = factory.CreateClient(_ => { });

        client.ShouldBeSameAs(customClient);
    }

    private static MqttClientOptions CreateOptions(TcpListener listener) =>
        new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithClientId("test-client")
            .Build();

    // Reads a whole packet and returns its first byte (type and flags)
    private static async Task<byte> ReadPacketAsync(NetworkStream stream)
    {
        using CancellationTokenSource timeout = new(Timeout);
        byte[] buffer = new byte[1];

        await stream.ReadExactlyAsync(buffer, timeout.Token);
        byte packetType = buffer[0];

        int remainingLength = 0;
        int multiplier = 1;

        do
        {
            await stream.ReadExactlyAsync(buffer, timeout.Token);
            remainingLength += (buffer[0] & 0x7F) * multiplier;
            multiplier *= 128;
        }
        while ((buffer[0] & 0x80) != 0);

        await stream.ReadExactlyAsync(new byte[remainingLength], timeout.Token);

        return packetType;
    }

    private sealed class CustomMqttNetClientFactory : MqttNetClientFactory, IMqttNetClientFactory
    {
        private readonly IMqttClient _client;

        public CustomMqttNetClientFactory(IMqttClient client)
            : base(Substitute.For<IMqttNetLogger>())
        {
            _client = client;
        }

        public new IMqttClient CreateClient() => _client;
    }
}
