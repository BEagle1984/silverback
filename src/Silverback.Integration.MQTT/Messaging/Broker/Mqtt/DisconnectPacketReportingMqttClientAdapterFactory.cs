// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Formatter;
using MQTTnet.Packets;

namespace Silverback.Messaging.Broker.Mqtt;

// MQTTnet reads each packet through the channel adapter: a received DISCONNECT packet is reported before MQTTnet processes it and
// closes the connection
internal sealed class DisconnectPacketReportingMqttClientAdapterFactory : IMqttClientAdapterFactory
{
    private readonly IMqttClientAdapterFactory _innerFactory;

    private readonly Action<MqttDisconnectPacket> _onDisconnectPacketReceived;

    public DisconnectPacketReportingMqttClientAdapterFactory(
        IMqttClientAdapterFactory innerFactory,
        Action<MqttDisconnectPacket> onDisconnectPacketReceived)
    {
        _innerFactory = innerFactory;
        _onDisconnectPacketReceived = onDisconnectPacketReceived;
    }

    public IMqttChannelAdapter CreateClientAdapter(MqttClientOptions options, MqttPacketInspector packetInspector, IMqttNetLogger logger)
    {
        IMqttChannelAdapter adapter = _innerFactory.CreateClientAdapter(options, packetInspector, logger);

        // Only MQTT 5 brokers send a DISCONNECT packet: MQTTnet decodes one received over MQTT 3.1.1 with a default reason code
        return options.ProtocolVersion >= MqttProtocolVersion.V500
            ? new DisconnectPacketReportingChannelAdapter(adapter, _onDisconnectPacketReceived)
            : adapter;
    }

    private sealed class DisconnectPacketReportingChannelAdapter : IMqttChannelAdapter
    {
        private readonly IMqttChannelAdapter _innerAdapter;

        private readonly Action<MqttDisconnectPacket> _onDisconnectPacketReceived;

        public DisconnectPacketReportingChannelAdapter(IMqttChannelAdapter innerAdapter, Action<MqttDisconnectPacket> onDisconnectPacketReceived)
        {
            _innerAdapter = innerAdapter;
            _onDisconnectPacketReceived = onDisconnectPacketReceived;
        }

        public long BytesReceived => _innerAdapter.BytesReceived;

        public long BytesSent => _innerAdapter.BytesSent;

        public X509Certificate2 ClientCertificate => _innerAdapter.ClientCertificate;

        public EndPoint RemoteEndPoint => _innerAdapter.RemoteEndPoint;

        public EndPoint LocalEndPoint => _innerAdapter.LocalEndPoint;

        public bool IsSecureConnection => _innerAdapter.IsSecureConnection;

        public MqttPacketFormatterAdapter PacketFormatterAdapter => _innerAdapter.PacketFormatterAdapter;

        public Task ConnectAsync(CancellationToken cancellationToken) => _innerAdapter.ConnectAsync(cancellationToken);

        public Task DisconnectAsync(CancellationToken cancellationToken) => _innerAdapter.DisconnectAsync(cancellationToken);

        public async Task<MqttPacket> ReceivePacketAsync(CancellationToken cancellationToken)
        {
            MqttPacket packet = await _innerAdapter.ReceivePacketAsync(cancellationToken).ConfigureAwait(false);

            if (packet is MqttDisconnectPacket disconnectPacket)
                _onDisconnectPacketReceived.Invoke(disconnectPacket);

            return packet;
        }

        public void ResetStatistics() => _innerAdapter.ResetStatistics();

        public Task SendPacketAsync(MqttPacket packet, CancellationToken cancellationToken) =>
            _innerAdapter.SendPacketAsync(packet, cancellationToken);

        public void Dispose() => _innerAdapter.Dispose();
    }
}
