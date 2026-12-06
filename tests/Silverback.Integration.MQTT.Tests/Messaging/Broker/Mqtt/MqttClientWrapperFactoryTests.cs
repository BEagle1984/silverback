// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class MqttClientWrapperFactoryTests
{
    [Fact]
    public void Create_ShouldCreateWrapper()
    {
        IMqttNetClientFactory clientFactory = Substitute.For<IMqttNetClientFactory>();
        clientFactory.CreateClient().Returns(Substitute.For<IMqttClient>());
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        ISilverbackLoggerFactory loggerFactory = new SilverbackLoggerFactorySubstitute();
        MqttClientWrapperFactory factory = new(clientFactory, callbacksInvoker, loggerFactory);
        MqttClientConfiguration clientConfiguration = new();

        IMqttClientWrapper wrapper = factory.Create("test", clientConfiguration);

        wrapper.Name.ShouldBe("test");
        wrapper.Configuration.ShouldBeSameAs(clientConfiguration);
    }

    [Fact]
    public void Create_ShouldLogDisconnectPacketsReportedByClient()
    {
        DisconnectPacketReportingClientFactory clientFactory = new();
        SilverbackLoggerSubstitute<MqttClientWrapper> logger = new();
        MqttClientWrapperFactory factory = new(clientFactory, Substitute.For<IBrokerClientCallbacksInvoker>(), new SingleLoggerFactory(logger));
        MqttClientConfiguration clientConfiguration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("test-broker")
            .WithClientId("test-client")
            .Consume(endpoint => endpoint.ConsumeFrom("topic1"))
            .Build();
        factory.Create("test", clientConfiguration);

        clientFactory.OnDisconnectPacketReceived.ShouldNotBeNull().Invoke(
            new MqttDisconnectPacket
            {
                ReasonCode = MqttDisconnectReasonCode.SessionTakenOver
            });

        logger.Received(
            LogLevel.Information,
            null,
            "Cause of the lost MQTT connection | ClientName: test, ClientId: test-client, Broker: Unspecified/test-broker:1883, Reason: SessionTakenOver",
            4025);
    }

    private sealed class SingleLoggerFactory : ISilverbackLoggerFactory
    {
        private readonly object _logger;

        public SingleLoggerFactory(object logger)
        {
            _logger = logger;
        }

        public ISilverbackLogger<TCategory> CreateLogger<TCategory>() => (ISilverbackLogger<TCategory>)_logger;
    }

    private sealed class DisconnectPacketReportingClientFactory : IMqttNetClientFactory, IDisconnectPacketReportingMqttNetClientFactory
    {
        public Action<MqttDisconnectPacket>? OnDisconnectPacketReceived { get; private set; }

        public IMqttClient CreateClient() => throw new InvalidOperationException("The packets wouldn't be reported.");

        public IMqttClient CreateClient(Action<MqttDisconnectPacket> onDisconnectPacketReceived)
        {
            OnDisconnectPacketReceived = onDisconnectPacketReceived;
            return Substitute.For<IMqttClient>();
        }
    }
}
