// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public async Task AddCallback_ShouldAddGlobalCallbacks()
    {
        List<object> invokedHandlers = [];
        TestBrokerClientsCallback factoryCallback = new();
        TestBrokerClientsCallback instanceCallback = new();
        IServiceProvider serviceProvider = GetServiceProviderWithCallbacks(builder =>
        {
            builder.AddCallback<TestBrokerClientsCallback>().ShouldBeSameAs(builder);
            builder.AddCallback(_ => factoryCallback).ShouldBeSameAs(builder);
            builder.AddCallback(instanceCallback).ShouldBeSameAs(builder);
        });

        await serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>().InvokeAsync<IBrokerClientsConfiguredCallback>(callback =>
        {
            invokedHandlers.Add(callback);
            return Task.CompletedTask;
        });

        invokedHandlers.Count.ShouldBe(3);
        invokedHandlers[0].ShouldBeOfType<TestBrokerClientsCallback>().ShouldNotBeOneOf(factoryCallback, instanceCallback);
        invokedHandlers[1].ShouldBeSameAs(factoryCallback);
        invokedHandlers[2].ShouldBeSameAs(instanceCallback);
    }

    [Fact]
    public async Task AddCallback_ShouldAddCallback_WhenConnectionIsConfiguredLater()
    {
        TestBrokerClientsCallback callback = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .AddCallback(callback)
            .WithConnectionToMessageBroker());

        await serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>().InvokeAsync<IBrokerClientsConfiguredCallback>(handler =>
            handler.OnBrokerClientsConfiguredAsync(new BrokerClientsConfiguredCallbackContext(Substitute.For<IBrokerClientCollection>())));

        callback.CallsCount.ShouldBe(1);
    }

    [Fact]
    public async Task OnBrokerClientsConfigured_ShouldAddHandler()
    {
        BrokerClientsConfiguredCallbackContext context = new(Substitute.For<IBrokerClientCollection>());
        BrokerClientsConfiguredCallbackContext? receivedContext = null;
        IServiceProvider serviceProvider = GetServiceProviderWithCallbacks(builder => builder
            .OnBrokerClientsConfigured(callbackContext =>
            {
                receivedContext = callbackContext;
                return Task.CompletedTask;
            })
            .ShouldBeSameAs(builder));

        await serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>()
            .InvokeAsync<IBrokerClientsConfiguredCallback>(callback => callback.OnBrokerClientsConfiguredAsync(context));

        receivedContext.ShouldBeSameAs(context);
    }

    [Fact]
    public async Task OnBrokerClientsConnected_ShouldAddHandler()
    {
        BrokerClientsConnectedCallbackContext context = new(Substitute.For<IBrokerClientCollection>(), TestContext.Current.CancellationToken);
        BrokerClientsConnectedCallbackContext? receivedContext = null;
        IServiceProvider serviceProvider = GetServiceProviderWithCallbacks(builder => builder
            .OnBrokerClientsConnected(callbackContext =>
            {
                receivedContext = callbackContext;
                return Task.CompletedTask;
            })
            .ShouldBeSameAs(builder));

        await serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>()
            .InvokeAsync<IBrokerClientsConnectedCallback>(callback => callback.OnBrokerClientsConnectedAsync(context));

        receivedContext.ShouldBeSameAs(context);
    }

    private static IServiceProvider GetServiceProviderWithCallbacks(Action<SilverbackBuilder> configureAction) =>
        ServiceProviderHelper.GetScopedServiceProvider(services => configureAction.Invoke(
            services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker()));

    private sealed class TestBrokerClientsCallback : IBrokerClientsConfiguredCallback
    {
        public int CallsCount { get; private set; }

        public Task OnBrokerClientsConfiguredAsync(BrokerClientsConfiguredCallbackContext context)
        {
            CallsCount++;
            return Task.CompletedTask;
        }
    }
}
