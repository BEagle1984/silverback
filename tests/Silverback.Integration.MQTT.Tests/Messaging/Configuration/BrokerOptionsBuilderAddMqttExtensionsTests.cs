// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration;

public class BrokerOptionsBuilderAddMqttExtensionsTests
{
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
}
