// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using MQTTnet;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

internal class MqttClientWrapperFactory : IMqttClientWrapperFactory
{
    private readonly IMqttNetClientFactory _clientFactory;

    private readonly IBrokerClientCallbacksInvoker _brokerClientCallbacksInvoker;

    private readonly ISilverbackLoggerFactory _silverbackLoggerFactory;

    public MqttClientWrapperFactory(
        IMqttNetClientFactory clientFactory,
        IBrokerClientCallbacksInvoker brokerClientCallbacksInvoker,
        ISilverbackLoggerFactory silverbackLoggerFactory)
    {
        _clientFactory = Check.NotNull(clientFactory);
        _brokerClientCallbacksInvoker = Check.NotNull(brokerClientCallbacksInvoker);
        _silverbackLoggerFactory = Check.NotNull(silverbackLoggerFactory);
    }

    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The client can't receive any packet before the wrapper connects it")]
    public IMqttClientWrapper Create(string name, MqttClientConfiguration configuration)
    {
        MqttClientWrapper? clientWrapper = null;

        IMqttClient mqttClient = _clientFactory is IDisconnectPacketReportingMqttNetClientFactory disconnectPacketReportingFactory
            ? disconnectPacketReportingFactory.CreateClient(disconnectPacket => clientWrapper!.OnDisconnectPacketReceived(disconnectPacket))
            : _clientFactory.CreateClient();

        clientWrapper = new MqttClientWrapper(
            name,
            mqttClient,
            configuration,
            _brokerClientCallbacksInvoker,
            _silverbackLoggerFactory.CreateLogger<MqttClientWrapper>());

        return clientWrapper;
    }
}
