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

namespace Silverback.Tests.Integration.Mqtt.Testing.Configuration;

public class SilverbackBuilderMqttTestingExtensionsTests
{
    [Fact]
    public void UseMockedMqtt_ShouldReplaceMqttClientFactoryWithMockedOne()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMqtt())
            .UseMockedMqtt());

        serviceProvider.GetRequiredService<IMqttNetClientFactory>().ShouldBeOfType<MockedMqttNetClientFactory>();
        serviceProvider.GetServices<IMqttNetClientFactory>().ShouldHaveSingleItem();
        serviceProvider.GetRequiredService<IInMemoryMqttBroker>().ShouldBeOfType<InMemoryMqttBroker>();
        serviceProvider.GetRequiredService<IMqttTestingHelper>().ShouldBeOfType<MqttTestingHelper>();
        serviceProvider.GetRequiredService<IMockedMqttOptions>().ConnectionDelay.ShouldBe(TimeSpan.FromMilliseconds(10));
    }

    [Fact]
    public void UseMockedMqtt_ShouldConfigureMockedMqttOptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMqtt())
            .UseMockedMqtt(mockedOptions => mockedOptions.DelayConnection(TimeSpan.FromSeconds(42))));

        serviceProvider.GetRequiredService<IMockedMqttOptions>().ConnectionDelay.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void UseMockedMqtt_ShouldApplyOptions_WhenCalledMoreThanOnce()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .UseMockedMqtt(mockedOptions => mockedOptions.DelayConnection(TimeSpan.FromSeconds(42))));

        serviceProvider.GetServices<IMockedMqttOptions>().ShouldHaveSingleItem().ConnectionDelay.ShouldBe(TimeSpan.FromSeconds(42));
    }
}
