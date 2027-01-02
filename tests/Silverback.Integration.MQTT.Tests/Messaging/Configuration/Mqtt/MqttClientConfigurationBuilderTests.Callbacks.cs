// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public partial class MqttClientConfigurationBuilderTests
{
    [Fact]
    public void AddCallback_ShouldAddCallbacksInOrder()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();
        TestCallback factoryCallback = new();
        TestCallback instanceCallback = new();

        builder.AddCallback<TestCallback>().ShouldBeSameAs(builder);
        builder.AddCallback(_ => factoryCallback).ShouldBeSameAs(builder);
        builder.AddCallback(instanceCallback).ShouldBeSameAs(builder);

        object[] handlers = [.. builder.Build().Callbacks.Select(callback => callback.GetHandler(Substitute.For<IServiceProvider>()))];
        handlers.Length.ShouldBe(3);
        handlers[0].ShouldBeOfType<TestCallback>().ShouldNotBeOneOf(factoryCallback, instanceCallback);
        handlers[1].ShouldBeSameAs(factoryCallback);
        handlers[2].ShouldBeSameAs(instanceCallback);
    }

    [Fact]
    public void AddCallback_ShouldNotChangeConfigurationAlreadyBuilt()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();
        builder.AddCallback(new TestCallback());
        MqttClientConfiguration configuration = builder.Build();

        builder.AddCallback(new TestCallback());

        configuration.Callbacks.ShouldHaveSingleItem();
        builder.Build().Callbacks.Count.ShouldBe(2);
    }

    [Fact]
    public void Build_ShouldNotAddCallbacks_WhenNoneIsAdded() =>
        GetBuilderWithValidConfigurationAndEndpoint().Build().Callbacks.ShouldBeEmpty();

    [Fact]
    public async Task OnConnected_ShouldAddHandler()
    {
        MqttClientConnectedCallbackContext expectedContext = new(new MqttClientInfo("client1", new MqttClientConfiguration()));
        MqttClientConnectedCallbackContext? receivedContext = null;
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnConnected(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }).ShouldBeSameAs(builder);

        IMqttClientConnectedCallback callback = GetSingleCallback<IMqttClientConnectedCallback>(builder);
        await callback.OnClientConnectedAsync(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnDisconnecting_ShouldAddHandler()
    {
        MqttClientDisconnectingCallbackContext expectedContext = new(new MqttClientInfo("client1", new MqttClientConfiguration()));
        MqttClientDisconnectingCallbackContext? receivedContext = null;
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnDisconnecting(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }).ShouldBeSameAs(builder);

        IMqttClientDisconnectingCallback callback = GetSingleCallback<IMqttClientDisconnectingCallback>(builder);
        await callback.OnClientDisconnectingAsync(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    private static TCallback GetSingleCallback<TCallback>(MqttClientConfigurationBuilder builder)
        where TCallback : class =>
        builder.Build().Callbacks
            .ShouldHaveSingleItem()
            .GetHandler(Substitute.For<IServiceProvider>())
            .ShouldBeAssignableTo<TCallback>()
            .ShouldNotBeNull();

    private sealed class TestCallback : IMqttClientConnectedCallback
    {
        public Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context) => Task.CompletedTask;
    }
}
