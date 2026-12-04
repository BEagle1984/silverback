// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Diagnostics.PacketInspection;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class DisconnectPacketReportingMqttClientAdapterFactoryTests
{
    [Fact]
    public async Task ReceivePacketAsync_ShouldReportDisconnectPacket()
    {
        MqttDisconnectPacket disconnectPacket = new();
        IMqttChannelAdapter innerAdapter = Substitute.For<IMqttChannelAdapter>();
        innerAdapter.ReceivePacketAsync(Arg.Any<CancellationToken>()).Returns(disconnectPacket);
        List<MqttDisconnectPacket> reportedPackets = [];
        IMqttChannelAdapter adapter = CreateAdapter(innerAdapter, reportedPackets);

        MqttPacket packet = await adapter.ReceivePacketAsync(CancellationToken.None);

        packet.ShouldBeSameAs(disconnectPacket);
        reportedPackets.ShouldBe([disconnectPacket]);
    }

    [Fact]
    public async Task ReceivePacketAsync_ShouldNotReportOtherPackets()
    {
        IMqttChannelAdapter innerAdapter = Substitute.For<IMqttChannelAdapter>();
        innerAdapter.ReceivePacketAsync(Arg.Any<CancellationToken>()).Returns(MqttPingRespPacket.Instance);
        List<MqttDisconnectPacket> reportedPackets = [];
        IMqttChannelAdapter adapter = CreateAdapter(innerAdapter, reportedPackets);

        MqttPacket packet = await adapter.ReceivePacketAsync(CancellationToken.None);

        packet.ShouldBeSameAs(MqttPingRespPacket.Instance);
        reportedPackets.ShouldBeEmpty();
    }

    [Fact]
    public void CreateClientAdapter_ShouldReturnInnerAdapter_WhenMqtt311()
    {
        IMqttChannelAdapter innerAdapter = Substitute.For<IMqttChannelAdapter>();

        IMqttChannelAdapter adapter = CreateAdapter(innerAdapter, [], MqttProtocolVersion.V311);

        adapter.ShouldBeSameAs(innerAdapter);
    }

    [Fact]
    public async Task CreateClientAdapter_ShouldForwardToInnerAdapter()
    {
        IMqttChannelAdapter innerAdapter = Substitute.For<IMqttChannelAdapter>();
        innerAdapter.BytesReceived.Returns(1);
        innerAdapter.BytesSent.Returns(2);
        innerAdapter.RemoteEndPoint.Returns(new IPEndPoint(IPAddress.Loopback, 1883));
        innerAdapter.LocalEndPoint.Returns(new IPEndPoint(IPAddress.Loopback, 1234));
        innerAdapter.IsSecureConnection.Returns(true);
        MqttPacketFormatterAdapter packetFormatterAdapter = new(MqttProtocolVersion.V500, new MqttBufferWriter(4096, 65536));
        innerAdapter.PacketFormatterAdapter.Returns(packetFormatterAdapter);
        MqttDisconnectPacket sentPacket = new();
        using CancellationTokenSource cancellationTokenSource = new();
        IMqttChannelAdapter adapter = CreateAdapter(innerAdapter, []);

        adapter.BytesReceived.ShouldBe(1);
        adapter.BytesSent.ShouldBe(2);
        adapter.ClientCertificate.ShouldBeNull();
        adapter.RemoteEndPoint.ShouldBe(new IPEndPoint(IPAddress.Loopback, 1883));
        adapter.LocalEndPoint.ShouldBe(new IPEndPoint(IPAddress.Loopback, 1234));
        adapter.IsSecureConnection.ShouldBeTrue();
        adapter.PacketFormatterAdapter.ShouldBeSameAs(packetFormatterAdapter);
        await adapter.ConnectAsync(cancellationTokenSource.Token);
        await adapter.SendPacketAsync(sentPacket, cancellationTokenSource.Token);
        await adapter.DisconnectAsync(cancellationTokenSource.Token);
        adapter.ResetStatistics();
        adapter.Dispose();

        _ = innerAdapter.Received(1).ClientCertificate;
        await innerAdapter.Received(1).ConnectAsync(cancellationTokenSource.Token);
        await innerAdapter.Received(1).SendPacketAsync(sentPacket, cancellationTokenSource.Token);
        await innerAdapter.Received(1).DisconnectAsync(cancellationTokenSource.Token);
        innerAdapter.Received(1).ResetStatistics();
        innerAdapter.Received(1).Dispose();
    }

    private static IMqttChannelAdapter CreateAdapter(
        IMqttChannelAdapter innerAdapter,
        List<MqttDisconnectPacket> reportedPackets,
        MqttProtocolVersion protocolVersion = MqttProtocolVersion.V500)
    {
        MqttClientOptions options = new()
        {
            ProtocolVersion = protocolVersion
        };
        MqttPacketInspector packetInspector = new(
            new MQTTnet.Internal.AsyncEvent<InspectMqttPacketEventArgs>(),
            Substitute.For<IMqttNetLogger>());
        IMqttNetLogger logger = Substitute.For<IMqttNetLogger>();
        IMqttClientAdapterFactory innerFactory = Substitute.For<IMqttClientAdapterFactory>();
        innerFactory.CreateClientAdapter(options, packetInspector, logger).Returns(innerAdapter);
        DisconnectPacketReportingMqttClientAdapterFactory factory = new(innerFactory, reportedPackets.Add);

        return factory.CreateClientAdapter(options, packetInspector, logger);
    }
}
