// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Configuration;

public class BrokerClientsBootstrapperTests
{
    [Fact]
    public async Task InitializeAllAsync_ShouldLogErrorAndContinue_WhenConfiguratorThrows()
    {
        RecordingBrokerClientsConfigurator recordingConfigurator = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddBrokerClientsConfigurator<ThrowingBrokerClientsConfigurator>()
            .AddBrokerClientsConfigurator(_ => recordingConfigurator));
        BrokerClientsBootstrapper bootstrapper = serviceProvider.GetRequiredService<BrokerClientsBootstrapper>();
        LoggerSubstitute<BrokerClientsConfigurationBuilder> logger = (LoggerSubstitute<BrokerClientsConfigurationBuilder>)serviceProvider
            .GetRequiredService<ILogger<BrokerClientsConfigurationBuilder>>();

        await bootstrapper.InitializeAllAsync();

        logger.Received(
            LogLevel.Critical,
            typeof(InvalidOperationException),
            "Error occurred configuring endpoints | Configurator: ThrowingBrokerClientsConfigurator",
            1102);
        recordingConfigurator.ConfigureCount.ShouldBe(1);
    }

    [Fact]
    public async Task InitializeAllAsync_ShouldInvokeConfiguredCallbacks()
    {
        BrokerClientsConfiguredCallbackContext? receivedContext = null;
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder
            .OnBrokerClientsConfigured(context =>
            {
                receivedContext = context;
                return Task.CompletedTask;
            }));

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        receivedContext.ShouldNotBeNull().Clients.ShouldBeSameAs(serviceProvider.GetRequiredService<IBrokerClientCollection>());
    }

    [Fact]
    public async Task InvokeClientsConnectedCallbacksAsync_ShouldPassClientsAndApplicationStoppingToken()
    {
        BrokerClientsConnectedCallbackContext? receivedContext = null;
        FakeHostApplicationLifetime applicationLifetime = new();
        IServiceProvider serviceProvider = GetServiceProvider(
            builder => builder.OnBrokerClientsConnected(context =>
            {
                receivedContext = context;
                return Task.CompletedTask;
            }),
            applicationLifetime);

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InvokeClientsConnectedCallbacksAsync(CancellationToken.None);

        receivedContext.ShouldNotBeNull().Clients.ShouldBeSameAs(serviceProvider.GetRequiredService<IBrokerClientCollection>());
        receivedContext.CancellationToken.IsCancellationRequested.ShouldBeFalse();
        applicationLifetime.TriggerApplicationStopping();
        receivedContext.CancellationToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeClientsConnectedCallbacksAsync_ShouldSkipOthersWithoutError_WhenCallbackIsCanceledByApplicationStopping(
        bool isAggregated)
    {
        bool isNextInvoked = false;
        FakeHostApplicationLifetime applicationLifetime = new();
        IServiceProvider serviceProvider = GetServiceProvider(
            builder => builder
                .OnBrokerClientsConnected(async context =>
                {
                    applicationLifetime.TriggerApplicationStopping();

                    if (isAggregated)
                        throw new AggregateException(new OperationCanceledException(), new TaskCanceledException());

                    await Task.Delay(Timeout.Infinite, context.CancellationToken);
                })
                .OnBrokerClientsConnected(_ =>
                {
                    isNextInvoked = true;
                    return Task.CompletedTask;
                }),
            applicationLifetime);

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InvokeClientsConnectedCallbacksAsync(CancellationToken.None);

        isNextInvoked.ShouldBeFalse();
        GetCallbacksLogger(serviceProvider)
            .DidNotReceive(LogLevel.Error, typeof(BrokerClientCallbackInvocationException), eventId: 1103);
        ((LoggerSubstitute<BrokerClientsConfigurationBuilder>)serviceProvider
                .GetRequiredService<ILogger<BrokerClientsConfigurationBuilder>>())
            .Received(
                LogLevel.Information,
                isAggregated ? typeof(AggregateException) : typeof(TaskCanceledException),
                eventId: 1105);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks are awaited before the disposal")]
    public async Task InvokeClientsConnectedCallbacksAsync_ShouldSkipOthers_WhenCallbackCompletesAfterCancellationOrApplicationStopping(
        bool isStopping)
    {
        bool isNextInvoked = false;
        using CancellationTokenSource cancellationTokenSource = new();
        FakeHostApplicationLifetime applicationLifetime = new();
        IServiceProvider serviceProvider = GetServiceProvider(
            builder => builder
                .OnBrokerClientsConnected(async _ =>
                {
                    if (isStopping)
                        applicationLifetime.TriggerApplicationStopping();
                    else
                        await cancellationTokenSource.CancelAsync();
                })
                .OnBrokerClientsConnected(_ =>
                {
                    isNextInvoked = true;
                    return Task.CompletedTask;
                }),
            applicationLifetime);

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>()
            .InvokeClientsConnectedCallbacksAsync(cancellationTokenSource.Token);

        isNextInvoked.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, "cancellation")]
    [InlineData(true, "failure")]
    [InlineData(true, "timeout")]
    [InlineData(true, "mixed")]
    [InlineData(true, "aggregated timeout")]
    public async Task InvokeClientsConnectedCallbacksAsync_ShouldLogAndThrow_WhenCallbackFailsForOtherReason(bool isStopping, string reason)
    {
        Exception exception = reason switch
        {
            "cancellation" => new OperationCanceledException("test"),
            "timeout" => new TaskCanceledException("test", new TimeoutException()),
            "aggregated timeout" => new AggregateException(new TaskCanceledException("test", new TimeoutException())),
            "mixed" => new AggregateException(new OperationCanceledException(), new InvalidOperationException("test")),
            _ => new InvalidOperationException("test")
        };
        FakeHostApplicationLifetime applicationLifetime = new();
        IServiceProvider serviceProvider = GetServiceProvider(
            builder => builder.OnBrokerClientsConnected(_ =>
            {
                if (isStopping)
                    applicationLifetime.TriggerApplicationStopping();

                throw exception;
            }),
            applicationLifetime);

        Func<Task> act = () => serviceProvider.GetRequiredService<BrokerClientsBootstrapper>()
            .InvokeClientsConnectedCallbacksAsync(CancellationToken.None)
            .AsTask();

        await act.ShouldThrowAsync<BrokerClientCallbackInvocationException>();
        GetCallbacksLogger(serviceProvider).Received(LogLevel.Error, typeof(BrokerClientCallbackInvocationException), eventId: 1103);
    }

    [Fact]
    public async Task InitializeAllAsync_ShouldDisposeHandlerAsynchronously()
    {
        List<AsyncDisposableCallback> callbacks = [];
        IServiceProvider serviceProvider = GetServiceProviderWithAsyncDisposableCallback(callbacks);

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        callbacks.ShouldHaveSingleItem().IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task InvokeClientsConnectedCallbacksAsync_ShouldDisposeHandlerAsynchronously()
    {
        List<AsyncDisposableCallback> callbacks = [];
        IServiceProvider serviceProvider = GetServiceProviderWithAsyncDisposableCallback(callbacks);

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InvokeClientsConnectedCallbacksAsync(CancellationToken.None);

        callbacks.ShouldHaveSingleItem().IsDisposed.ShouldBeTrue();
    }

    private static IServiceProvider GetServiceProviderWithAsyncDisposableCallback(List<AsyncDisposableCallback> callbacks) =>
        GetServiceProvider(builder =>
        {
            builder.Services.AddScoped(_ =>
            {
                AsyncDisposableCallback callback = new();
                callbacks.Add(callback);
                return callback;
            });
            builder.AddCallback<AsyncDisposableCallback>();
        });

    private static IServiceProvider GetServiceProvider(
        Action<SilverbackBuilder> configureAction,
        FakeHostApplicationLifetime? applicationLifetime = null) =>
        ServiceProviderHelper.GetScopedServiceProvider(
            services => configureAction.Invoke(
                services
                    .AddLoggerSubstitute()
                    .AddSilverback()
                    .WithConnectionToMessageBroker()),
            applicationLifetime);

    private static LoggerSubstitute<BrokerClientCallbacksInvoker> GetCallbacksLogger(IServiceProvider serviceProvider) =>
        (LoggerSubstitute<BrokerClientCallbacksInvoker>)serviceProvider.GetRequiredService<ILogger<BrokerClientCallbacksInvoker>>();

    private sealed class AsyncDisposableCallback : IBrokerClientsConfiguredCallback, IBrokerClientsConnectedCallback, IAsyncDisposable
    {
        public bool IsDisposed { get; private set; }

        public Task OnBrokerClientsConfiguredAsync(BrokerClientsConfiguredCallbackContext context) => Task.CompletedTask;

        public Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingBrokerClientsConfigurator : IBrokerClientsConfigurator
    {
        public void Configure(BrokerClientsConfigurationBuilder builder) => throw new InvalidOperationException("test");
    }

    private sealed class RecordingBrokerClientsConfigurator : IBrokerClientsConfigurator
    {
        public int ConfigureCount { get; private set; }

        public void Configure(BrokerClientsConfigurationBuilder builder) => ConfigureCount++;
    }
}
