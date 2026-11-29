// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Logging;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration;

public class BrokerOptionsBuilderAddMqttExtensionsTests
{
    [Fact]
    public void AddMqtt_ShouldRegisterMqttIdentifiersTracker()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMqtt()));

        IBrokerMessageIdentifiersTracker tracker = serviceProvider.GetRequiredService<IBrokerMessageIdentifiersTrackerFactory>()
            .GetTracker(new MqttConsumerEndpointConfiguration(), serviceProvider);

        tracker.ShouldBeOfType<MqttMessageIdentifiersTracker>();
    }

    [Fact]
    public void AddMqtt_ShouldRegisterServicesOnce_WhenCalledTwice()
    {
        ServiceCollection services = [];

        services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMqtt().AddMqtt());

        services.Count(descriptor => descriptor.ServiceType == typeof(MqttClientsConfigurationActions)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(IBrokerClientsInitializer)).ShouldBe(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(MqttClientsInitializer)).ShouldBe(1);
    }

    [Fact]
    public void AddMqtt_ShouldKeepIdentifiersTracker_WhenAlreadyRegistered()
    {
        IBrokerMessageIdentifiersTracker customTracker = Substitute.For<IBrokerMessageIdentifiersTracker>();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options =>
            {
                options.SilverbackBuilder.Services.GetSingletonServiceInstance<BrokerMessageIdentifiersTrackerFactory>()
                    .ShouldNotBeNull()
                    .AddFactory<MqttConsumerEndpointConfiguration>(_ => customTracker);

                options.AddMqtt();
            }));

        IBrokerMessageIdentifiersTracker tracker = serviceProvider.GetRequiredService<IBrokerMessageIdentifiersTrackerFactory>()
            .GetTracker(new MqttConsumerEndpointConfiguration(), serviceProvider);

        tracker.ShouldBeSameAs(customTracker);
    }

    [Fact]
    public void AddMqtt_ShouldThrow_WhenNotConnectedToMessageBroker()
    {
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(new ServiceCollection()));

        Action act = () => builder.AddMqtt();

        // The exact message isn't asserted, since it misspells the factory type name
        act.ShouldThrow<InvalidOperationException>().Message.ShouldEndWith(
            "TrackerFactory not found, WithConnectionToMessageBroker has not been called.");
    }
}
