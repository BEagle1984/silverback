// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker.Callbacks;

public class BrokerClientCallbacksInvokerTests
{
    private interface ICallbackOne : IBrokerClientsCallback
    {
        void Handle();
    }

    private interface ICallbackTwo : IBrokerClientsCallback
    {
        void Handle();
    }

    private interface ICallbackOneAsync : IBrokerClientsCallback
    {
        Task HandleAsync();
    }

    private interface ICallbackTwoAsync : IBrokerClientsCallback
    {
        Task HandleAsync();
    }

    [Fact]
    public void Invoke_ShouldInvokeMatchingHandlers()
    {
        CallbackOneHandlerOne callbackOneHandlerOne = new();
        CallbackOneHandlerTwo callbackOneHandlerTwo = new();
        CallbackTwoHandlerOne callbackTwoHandlerOne = new();

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(callbackOneHandlerOne)
            .AddCallback(callbackOneHandlerTwo)
            .AddCallback(callbackTwoHandlerOne));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
        callbackOneHandlerTwo.CallCount.ShouldBe(1);
        callbackTwoHandlerOne.CallCount.ShouldBe(0);
    }

    [Fact]
    public void Invoke_ShouldCreateScope()
    {
        CallbackOneHandlerOne callbackOneHandlerOne = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(_ => callbackOneHandlerOne));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public void Invoke_ShouldResolveUsingSpecifiedProvider()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<CallbackOneHandlerOne>());

        CallbackOneHandlerOne callbackOneHandlerOne = new();
        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider.GetService(typeof(CallbackOneHandlerOne)).Returns(callbackOneHandlerOne);

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle(), substituteServiceProvider);

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public void Invoke_ShouldInvokeRegisteredService_WhenTypeIsInterface()
    {
        CallbackOneHandlerOne handler = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSingleton<IBrokerClientsCallback>(handler)
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<IBrokerClientsCallback>());

        serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>().Invoke<ICallbackOne>(callback => callback.Handle());

        handler.CallCount.ShouldBe(1);
    }

    [Fact]
    public void Invoke_ShouldNotInvokeAnyHandler_WhenOneCannotBeCreated()
    {
        CallbackOneHandlerOne handler = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(handler)
            .AddCallback(_ => throw new InvalidOperationException("test")));

        Action act = () => serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>()
            .Invoke<ICallbackOne>(callback => callback.Handle());

        act.ShouldThrow<BrokerClientCallbackInvocationException>();
        handler.CallCount.ShouldBe(0);
    }

    [Fact]
    public void Invoke_ShouldInvokeFactoryForEachEvent()
    {
        CallbackOneHandlerOne callbackOneHandlerOne = new();
        Queue<IBrokerClientsCallback> handlers = new([new CallbackTwoHandlerOne(), callbackOneHandlerOne]);
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(_ => handlers.Dequeue()));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle());
        callbackOneHandlerOne.CallCount.ShouldBe(0);

        invoker.Invoke<ICallbackOne>(handler => handler.Handle());
        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public void Invoke_ShouldNotResolveHandler_WhenTypeDoesNotMatch()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<CallbackTwoHandlerOne>());

        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider.GetService(typeof(CallbackTwoHandlerOne)).Returns(new CallbackTwoHandlerOne());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle(), substituteServiceProvider);
        invoker.Invoke<ICallbackOne>(handler => handler.Handle(), substituteServiceProvider);

        substituteServiceProvider.DidNotReceiveWithAnyArgs().GetService(null!);
    }

    [Fact]
    public void Invoke_ShouldLogAndRethrowHandlerExceptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<ThrowingCallbackOneHandler>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        LoggerSubstitute<BrokerClientCallbacksInvoker> logger = (LoggerSubstitute<BrokerClientCallbacksInvoker>)serviceProvider
            .GetRequiredService<ILogger<BrokerClientCallbacksInvoker>>();

        Action act = () => invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        BrokerClientCallbackInvocationException exception = act.ShouldThrow<BrokerClientCallbackInvocationException>();
        exception.InnerException.ShouldBeOfType<InvalidOperationException>();
        logger.Received(
            LogLevel.Error,
            typeof(BrokerClientCallbackInvocationException),
            "Error occurred invoking callback handlers",
            1103);
    }

    [Fact]
    public void Invoke_ShouldLogAndThrowInvocationException_WhenCallbacksCannotBeResolved()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(_ => throw new InvalidOperationException("test")));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        LoggerSubstitute<BrokerClientCallbacksInvoker> logger = (LoggerSubstitute<BrokerClientCallbacksInvoker>)serviceProvider
            .GetRequiredService<ILogger<BrokerClientCallbacksInvoker>>();

        Action act = () => invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        BrokerClientCallbackInvocationException exception = act.ShouldThrow<BrokerClientCallbackInvocationException>();
        exception.Message.ShouldStartWith("Error occurred invoking the callbacks of type ICallbackOne.");
        exception.InnerException.ShouldBeOfType<InvalidOperationException>();
        logger.Received(
            LogLevel.Error,
            typeof(BrokerClientCallbackInvocationException),
            "Error occurred invoking callback handlers",
            1103);
    }

    [Fact]
    public void Invoke_ShouldDisposeScope_WhenCallbacksCannotBeResolved()
    {
        IServiceScope scope = Substitute.For<IServiceScope>();

        IServiceScopeFactory serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().Returns(scope);

        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
            [BrokerCallbackRegistration.FromFactory(_ => throw new InvalidOperationException("test"))],
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        Action act = () => invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        act.ShouldThrow<BrokerClientCallbackInvocationException>();
        scope.Received(1).Dispose();
    }

    [Fact]
    public void Invoke_ShouldLogAndThrowInvocationException_WhenServiceIsOnlyAsyncDisposable()
    {
        CallbackOneHandlerOne callbackOneHandlerOne = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddScoped<AsyncDisposableCallbackOneHandlerAsync>()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(callbackOneHandlerOne)
            .AddCallback(provider => provider.GetRequiredService<AsyncDisposableCallbackOneHandlerAsync>()));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        LoggerSubstitute<BrokerClientCallbacksInvoker> logger = (LoggerSubstitute<BrokerClientCallbacksInvoker>)serviceProvider
            .GetRequiredService<ILogger<BrokerClientCallbacksInvoker>>();

        Action act = () => invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        BrokerClientCallbackInvocationException exception = act.ShouldThrow<BrokerClientCallbackInvocationException>();
        exception.Message.ShouldBe(
            "Error occurred disposing the services resolved for the callbacks of type ICallbackOne. These callbacks are invoked " +
            "synchronously, so a service that implements IAsyncDisposable must implement IDisposable too. See inner exception for details.");
        exception.InnerException.ShouldBeOfType<InvalidOperationException>()
            .Message.ShouldContain(nameof(AsyncDisposableCallbackOneHandlerAsync));
        callbackOneHandlerOne.CallCount.ShouldBe(1);
        logger.Received(
            LogLevel.Error,
            typeof(BrokerClientCallbackInvocationException),
            "Error occurred invoking callback handlers",
            1103);
    }

    [Fact]
    public void Invoke_ShouldInvokeCallbackDuringShutdown()
    {
        CallbackOneHandlerOne callbackOneHandlerOne = new();
        FakeHostApplicationLifetime hostApplicationLifetime = new();

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(
            services => services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker()
                .AddCallback(callbackOneHandlerOne),
            hostApplicationLifetime);

        hostApplicationLifetime.TriggerApplicationStopping();

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public void Invoke_ShouldNotInvokeCallbackDuringShutdown_WhenExplicitlyDisabled()
    {
        CallbackOneHandlerOne callbackOneHandlerOne = new();
        FakeHostApplicationLifetime hostApplicationLifetime = new();

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(
            services => services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker()
                .AddCallback(callbackOneHandlerOne),
            hostApplicationLifetime);

        hostApplicationLifetime.TriggerApplicationStopping();

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        invoker.Invoke<ICallbackOne>(handler => handler.Handle(), invokeDuringShutdown: false);

        callbackOneHandlerOne.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task InvokeAsync_ShouldInvokeMatchingHandlers()
    {
        CallbackOneHandlerOneAsync callbackOneHandlerOne = new();
        CallbackOneHandlerTwoAsync callbackOneHandlerTwo = new();
        CallbackTwoHandlerOneAsync callbackTwoHandlerOne = new();

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(callbackOneHandlerOne)
            .AddCallback(callbackOneHandlerTwo)
            .AddCallback(callbackTwoHandlerOne));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
        callbackOneHandlerTwo.CallCount.ShouldBe(1);
        callbackTwoHandlerOne.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task InvokeAsync_ShouldCreateScoped()
    {
        CallbackOneHandlerOneAsync callbackOneHandlerOne = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(_ => callbackOneHandlerOne));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task InvokeAsync_ShouldDisposeScopeAsynchronously()
    {
        AsyncDisposableCallbackOneHandlerAsync callbackOneHandlerOne = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<AsyncDisposableCallbackOneHandlerAsync>()
            .Services.AddScoped(_ => callbackOneHandlerOne));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
        callbackOneHandlerOne.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task InvokeAsync_ShouldResolvedUsingSpecifiedProvider()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<CallbackOneHandlerOneAsync>());

        CallbackOneHandlerOneAsync callbackOneHandlerOne = new();
        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider.GetService(typeof(CallbackOneHandlerOneAsync)).Returns(callbackOneHandlerOne);

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(
            handler => handler.HandleAsync(),
            substituteServiceProvider);

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task InvokeAsync_ShouldNotResolveHandler_WhenTypeDoesNotMatch()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<CallbackTwoHandlerOneAsync>());

        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider.GetService(typeof(CallbackTwoHandlerOneAsync)).Returns(new CallbackTwoHandlerOneAsync());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(
            handler => handler.HandleAsync(),
            substituteServiceProvider);
        await invoker.InvokeAsync<ICallbackOneAsync>(
            handler => handler.HandleAsync(),
            substituteServiceProvider);

        substituteServiceProvider.DidNotReceiveWithAnyArgs().GetService(null!);
    }

    [Fact]
    public async Task InvokeAsync_ShouldLogAndRethrowHandlerExceptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<ThrowingCallbackOneHandlerAsync>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        LoggerSubstitute<BrokerClientCallbacksInvoker> logger = (LoggerSubstitute<BrokerClientCallbacksInvoker>)serviceProvider
            .GetRequiredService<ILogger<BrokerClientCallbacksInvoker>>();

        Func<Task> act = () => invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync()).AsTask();

        BrokerClientCallbackInvocationException exception = await act.ShouldThrowAsync<BrokerClientCallbackInvocationException>();
        exception.InnerException.ShouldBeOfType<InvalidOperationException>();
        logger.Received(
            LogLevel.Error,
            typeof(BrokerClientCallbackInvocationException),
            "Error occurred invoking callback handlers",
            1103);
    }

    [Fact]
    public async Task InvokeAsync_ShouldLogAndThrowInvocationException_WhenCallbacksCannotBeResolved()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(_ => throw new InvalidOperationException("test")));

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        LoggerSubstitute<BrokerClientCallbacksInvoker> logger = (LoggerSubstitute<BrokerClientCallbacksInvoker>)serviceProvider
            .GetRequiredService<ILogger<BrokerClientCallbacksInvoker>>();

        Func<Task> act = () => invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync()).AsTask();

        BrokerClientCallbackInvocationException exception = await act.ShouldThrowAsync<BrokerClientCallbackInvocationException>();
        exception.Message.ShouldStartWith("Error occurred invoking the callbacks of type ICallbackOneAsync.");
        exception.InnerException.ShouldBeOfType<InvalidOperationException>();
        logger.Received(
            LogLevel.Error,
            typeof(BrokerClientCallbackInvocationException),
            "Error occurred invoking callback handlers",
            1103);
    }

    [Fact]
    public async Task InvokeAsync_ShouldDisposeScope_WhenScopeIsNotAsyncDisposable()
    {
        CallbackOneHandlerOneAsync callbackOneHandlerOne = new();
        IServiceScope scope = Substitute.For<IServiceScope>();

        IServiceScopeFactory serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().Returns(scope);

        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
            [BrokerCallbackRegistration.FromInstance(callbackOneHandlerOne)],
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        await invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
        scope.Received(1).Dispose();
    }

    [Fact]
    public async Task InvokeAsync_ShouldDisposeScope_WhenCallbacksCannotBeResolved()
    {
        IServiceScope scope = Substitute.For<IServiceScope>();

        IServiceScopeFactory serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().Returns(scope);

        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
            [BrokerCallbackRegistration.FromFactory(_ => throw new InvalidOperationException("test"))],
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        Func<Task> act = () => invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync()).AsTask();

        await act.ShouldThrowAsync<BrokerClientCallbackInvocationException>();
        scope.Received(1).Dispose();
    }

    [Fact]
    public async Task InvokeAsync_ShouldInvokeCallbackDuringShutdown()
    {
        CallbackOneHandlerOneAsync callbackOneHandlerOne = new();
        FakeHostApplicationLifetime hostApplicationLifetime = new();

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(
            services => services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker()
                .AddCallback(callbackOneHandlerOne),
            hostApplicationLifetime);

        hostApplicationLifetime.TriggerApplicationStopping();

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        await invoker.InvokeAsync<ICallbackOneAsync>(handler => handler.HandleAsync());

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task InvokeAsync_ShouldNotInvokeCallbackDuringShutdown_WhenExplicitlyDisabled()
    {
        CallbackOneHandlerOneAsync callbackOneHandlerOne = new();
        FakeHostApplicationLifetime hostApplicationLifetime = new();

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(
            services => services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker()
                .AddCallback(callbackOneHandlerOne),
            hostApplicationLifetime);

        hostApplicationLifetime.TriggerApplicationStopping();

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();
        await invoker.InvokeAsync<ICallbackOneAsync>(
            handler => handler.HandleAsync(),
            invokeDuringShutdown: false);

        callbackOneHandlerOne.CallCount.ShouldBe(0);
    }

    [Fact]
    public void Invoke_ObjectDisposedThrownCreatingScope_ExceptionIgnored()
    {
        IServiceScopeFactory? serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().ThrowsForAnyArgs(_ => new ObjectDisposedException("test"));
        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
            [BrokerCallbackRegistration.FromInstance(new CallbackOneHandlerOne())],
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        Action act = () => invoker.Invoke<ICallbackOne>(callback => callback.Handle());

        act.ShouldNotThrow();
    }

    [Fact]
    public Task InvokeAsync_ObjectDisposedThrownCreatingScope_ExceptionIgnored()
    {
        IServiceScopeFactory? serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().ThrowsForAnyArgs(_ => new ObjectDisposedException("test"));
        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
            [BrokerCallbackRegistration.FromInstance(new CallbackOneHandlerOneAsync())],
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        Func<Task> act = () => invoker.InvokeAsync<ICallbackOneAsync>(callback => callback.HandleAsync()).AsTask();

        return act.ShouldNotThrowAsync();
    }

    [Fact]
    public void Invoke_ShouldNotCreateScope_WhenNoCallbackIsRegisteredForEvent()
    {
        IServiceScopeFactory serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
            [BrokerCallbackRegistration.FromInstance(new CallbackTwoHandlerOne())],
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        serviceScopeFactory.DidNotReceive().CreateScope();
    }

    [Fact]
    public void Invoke_ShouldInvokeHandlersInRegistrationOrder()
    {
        List<ICallbackOne> invokedHandlers = [];
        CallbackOneHandlerOne handlerOne = new();
        CallbackOneHandlerTwo handlerTwo = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback(_ => handlerTwo)
            .AddCallback(handlerOne)
            .AddCallback<CallbackOneHandlerThree>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(invokedHandlers.Add);

        invokedHandlers.Count.ShouldBe(3);
        invokedHandlers[0].ShouldBeSameAs(handlerTwo);
        invokedHandlers[1].ShouldBeSameAs(handlerOne);
        invokedHandlers[2].ShouldBeOfType<CallbackOneHandlerThree>();
    }

    [Fact]
    public void Invoke_ShouldCreateNewHandlerEachTime_WhenTypeIsNotRegistered()
    {
        List<ICallbackOne> invokedHandlers = [];
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<CallbackOneHandlerOne>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(invokedHandlers.Add);
        invoker.Invoke<ICallbackOne>(invokedHandlers.Add);

        invokedHandlers.Count.ShouldBe(2);
        invokedHandlers[0].ShouldNotBeSameAs(invokedHandlers[1]);
    }

    [Fact]
    public void Invoke_ShouldReuseHandler_WhenTypeIsRegisteredAsSingleton()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSingleton<CallbackOneHandlerOne>()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<CallbackOneHandlerOne>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle());
        invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        serviceProvider.GetRequiredService<CallbackOneHandlerOne>().CallCount.ShouldBe(2);
    }

    [Fact]
    public async Task InvokeAsync_ShouldNotDisposeHandler_WhenTypeIsNotRegistered()
    {
        ICallbackOneAsync? invokedHandler = null;
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddCallback<AsyncDisposableCallbackOneHandlerAsync>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(handler =>
        {
            invokedHandler = handler;
            return Task.CompletedTask;
        });

        invokedHandler.ShouldBeOfType<AsyncDisposableCallbackOneHandlerAsync>().IsDisposed.ShouldBeFalse();
    }

    private sealed class CallbackOneHandlerOne : ICallbackOne
    {
        public int CallCount { get; private set; }

        public void Handle() => CallCount++;
    }

    private sealed class CallbackOneHandlerTwo : ICallbackOne
    {
        public int CallCount { get; private set; }

        public void Handle() => CallCount++;
    }

    private sealed class CallbackOneHandlerThree : ICallbackOne, ISorted
    {
        public int SortIndex => -1;

        public void Handle()
        {
        }
    }

    private sealed class CallbackTwoHandlerOne : ICallbackTwo
    {
        public int CallCount { get; private set; }

        public void Handle() => CallCount++;
    }

    private sealed class ThrowingCallbackOneHandler : ICallbackOne
    {
        public void Handle() => throw new InvalidOperationException("test");
    }

    private sealed class CallbackOneHandlerOneAsync : ICallbackOneAsync
    {
        public int CallCount { get; private set; }

        public Task HandleAsync()
        {
            CallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class CallbackOneHandlerTwoAsync : ICallbackOneAsync
    {
        public int CallCount { get; private set; }

        public Task HandleAsync()
        {
            CallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class CallbackTwoHandlerOneAsync : ICallbackTwoAsync
    {
        public int CallCount { get; private set; }

        public Task HandleAsync()
        {
            CallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class AsyncDisposableCallbackOneHandlerAsync : ICallbackOneAsync, IAsyncDisposable
    {
        public int CallCount { get; private set; }

        public bool IsDisposed { get; private set; }

        public Task HandleAsync()
        {
            CallCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingCallbackOneHandlerAsync : ICallbackOneAsync
    {
        public Task HandleAsync() => throw new InvalidOperationException("test");
    }
}
