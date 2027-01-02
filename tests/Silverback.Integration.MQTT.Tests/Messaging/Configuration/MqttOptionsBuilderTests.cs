// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration;

public class MqttOptionsBuilderTests
{
    [Fact]
    public async Task AddCallback_ShouldAddBrokerWideCallbacksInvokedBeforeClientOnes()
    {
        List<object> invokedHandlers = [];
        TestCallback factoryCallback = new();
        TestCallback instanceCallback = new();
        TestCallback clientCallback = new();
        IBrokerClientCallbacksInvoker invoker = GetInvoker(
            builder =>
            {
                builder.AddCallback<TestCallback>().ShouldBeSameAs(builder);
                builder.AddCallback(_ => factoryCallback).ShouldBeSameAs(builder);
                builder.AddCallback(instanceCallback).ShouldBeSameAs(builder);
            },
            BrokerCallbackRegistration.FromInstance(clientCallback));

        await invoker.InvokeAsync<IMqttClientConnectedCallback>(callback =>
        {
            invokedHandlers.Add(callback);
            return Task.CompletedTask;
        });

        invokedHandlers.Count.ShouldBe(4);
        invokedHandlers[0].ShouldBeOfType<TestCallback>().ShouldNotBeOneOf(factoryCallback, instanceCallback, clientCallback);
        invokedHandlers[1].ShouldBeSameAs(factoryCallback);
        invokedHandlers[2].ShouldBeSameAs(instanceCallback);
        invokedHandlers[3].ShouldBeSameAs(clientCallback);
    }

    [Fact]
    public async Task OnConnected_ShouldAddHandler()
    {
        MqttClientConnectedCallbackContext expectedContext = new(new MqttClientInfo("client1", new MqttClientConfiguration()));
        MqttClientConnectedCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnConnected(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }));

        await invoker.InvokeAsync<IMqttClientConnectedCallback>(callback => callback.OnClientConnectedAsync(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnDisconnecting_ShouldAddHandler()
    {
        MqttClientDisconnectingCallbackContext expectedContext = new(new MqttClientInfo("client1", new MqttClientConfiguration()));
        MqttClientDisconnectingCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnDisconnecting(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }));

        await invoker.InvokeAsync<IMqttClientDisconnectingCallback>(callback => callback.OnClientDisconnectingAsync(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    private static IBrokerClientCallbacksInvoker GetInvoker(
        Action<MqttOptionsBuilder> configureAction,
        params BrokerCallbackRegistration[] clientCallbacks) =>
        ServiceProviderHelper.GetServiceProvider(services => services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMqtt(configureAction)))
            .GetRequiredService<BrokerClientCallbacksInvokerFactory>()
            .Create<IMqttClientCallback>(clientCallbacks);

    private sealed class TestCallback : IMqttClientConnectedCallback
    {
        public Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context) => Task.CompletedTask;
    }
}
