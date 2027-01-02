// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Logging;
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
        BrokerClientCallbacksInvokerFactory callbacksInvokerFactory = ServiceProviderHelper
            .GetServiceProvider(services => services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMqtt()))
            .GetRequiredService<BrokerClientCallbacksInvokerFactory>();
        ISilverbackLoggerFactory loggerFactory = new SilverbackLoggerFactorySubstitute();
        MqttClientWrapperFactory factory = new(clientFactory, callbacksInvokerFactory, TimeProvider.System, loggerFactory);
        MqttClientConfiguration clientConfiguration = new();

        IMqttClientWrapper wrapper = factory.Create("test", clientConfiguration);

        wrapper.Name.ShouldBe("test");
        wrapper.Configuration.ShouldBeSameAs(clientConfiguration);
    }
}
