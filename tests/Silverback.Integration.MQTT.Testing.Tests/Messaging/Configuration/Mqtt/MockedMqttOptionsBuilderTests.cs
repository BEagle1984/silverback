// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Configuration.Mqtt;

public class MockedMqttOptionsBuilderTests
{
    [Fact]
    public void DelayConnection_ShouldSetConnectionDelay()
    {
        MockedMqttOptions options = new();
        ServiceCollection services = [];
        services.AddSingleton<IMockedMqttOptions>(options);
        MockedMqttOptionsBuilder builder = new(services);

        IMockedMqttOptionsBuilder result = builder.DelayConnection(TimeSpan.FromSeconds(3));

        result.ShouldBeSameAs(builder);
        options.ConnectionDelay.ShouldBe(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void MockedMqttOptions_ShouldThrow_WhenOptionsAreNotRegistered()
    {
        MockedMqttOptionsBuilder builder = new(new ServiceCollection());

        Action act = () => builder.DelayConnection(TimeSpan.FromSeconds(3));

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("IMockedMqttOptions not found, AddMockedMqtt has not been called.");
    }
}
