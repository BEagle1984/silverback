// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Configuration;

public class BrokerOptionsBuilderMqttTestingExtensionsTests
{
    [Fact]
    public void AddMockedMqtt_ShouldRegisterMqttWithMockedClientFactory()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt()));

        serviceProvider.GetRequiredService<IMqttNetClientFactory>().ShouldBeOfType<MockedMqttNetClientFactory>();
        serviceProvider.GetServices<IMqttNetClientFactory>().ShouldHaveSingleItem();
        serviceProvider.GetRequiredService<IInMemoryMqttBroker>().ShouldBeOfType<InMemoryMqttBroker>();
        serviceProvider.GetRequiredService<IMqttTestingHelper>().ShouldBeOfType<MqttTestingHelper>();

        using IServiceScope scope = serviceProvider.CreateScope();
        scope.ServiceProvider.GetServices<IBrokerClientsInitializer>().ShouldNotBeEmpty();
    }

    [Fact]
    public void AddMockedMqtt_ShouldConfigureMockedMqttOptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt(mockedOptions => mockedOptions.DelayConnection(TimeSpan.Zero))));

        serviceProvider.GetRequiredService<IMockedMqttOptions>().ConnectionDelay.ShouldBe(TimeSpan.Zero);
    }
}
