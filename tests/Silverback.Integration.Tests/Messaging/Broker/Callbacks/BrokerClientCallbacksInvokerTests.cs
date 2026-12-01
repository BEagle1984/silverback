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
    private interface ICallbackOne : IBrokerClientCallback
    {
        void Handle();
    }

    private interface ICallbackTwo : IBrokerClientCallback
    {
        void Handle();
    }

    private interface ICallbackOneAsync : IBrokerClientCallback
    {
        Task HandleAsync();
    }

    private interface ICallbackTwoAsync : IBrokerClientCallback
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
            .AddSingletonBrokerClientCallback(callbackOneHandlerOne)
            .AddSingletonBrokerClientCallback(callbackOneHandlerTwo)
            .AddSingletonBrokerClientCallback(callbackTwoHandlerOne));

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
            .AddScopedBrokerClientCallback(_ => callbackOneHandlerOne));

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
            .WithConnectionToMessageBroker());

        CallbackOneHandlerOne callbackOneHandlerOne = new();
        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider
            .GetService(typeof(IEnumerable<IBrokerClientCallback>))
            .Returns(new[] { callbackOneHandlerOne });

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle(), substituteServiceProvider);

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public void Invoke_ShouldResolveOnlyOnce_WhenNoMatchingHandler()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker());

        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider
            .GetService(typeof(IEnumerable<IBrokerClientCallback>))
            .Returns(Array.Empty<IBrokerClientCallback>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        invoker.Invoke<ICallbackOne>(handler => handler.Handle(), substituteServiceProvider);
        invoker.Invoke<ICallbackTwo>(handler => handler.Handle(), substituteServiceProvider);
        invoker.Invoke<ICallbackOne>(handler => handler.Handle(), substituteServiceProvider);

        substituteServiceProvider.ReceivedWithAnyArgs(1).GetService(null!);
    }

    [Fact]
    public void Invoke_ShouldLogAndRethrowHandlerExceptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddTransientBrokerClientCallback<ThrowingCallbackOneHandler>());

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
            .AddTransientBrokerClientCallback(_ => throw new InvalidOperationException("test")));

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
        IServiceProvider scopedServiceProvider = Substitute.For<IServiceProvider>();
        scopedServiceProvider
            .GetService(typeof(IEnumerable<IBrokerClientCallback>))
            .Throws(new InvalidOperationException("test"));

        IServiceScope scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(scopedServiceProvider);

        IServiceScopeFactory serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().Returns(scope);

        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        Action act = () => invoker.Invoke<ICallbackOne>(handler => handler.Handle());

        act.ShouldThrow<BrokerClientCallbackInvocationException>();
        scope.Received(1).Dispose();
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
                .AddSingletonBrokerClientCallback(callbackOneHandlerOne),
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
                .AddSingletonBrokerClientCallback(callbackOneHandlerOne),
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
            .AddSingletonBrokerClientCallback(callbackOneHandlerOne)
            .AddSingletonBrokerClientCallback(callbackOneHandlerTwo)
            .AddSingletonBrokerClientCallback(callbackTwoHandlerOne));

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
            .AddScopedBrokerClientCallback(_ => callbackOneHandlerOne));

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
            .AddScopedBrokerClientCallback(_ => callbackOneHandlerOne));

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
            .WithConnectionToMessageBroker());

        CallbackOneHandlerOneAsync callbackOneHandlerOne = new();
        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider
            .GetService(typeof(IEnumerable<IBrokerClientCallback>))
            .Returns(new[] { callbackOneHandlerOne });

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(
            handler => handler.HandleAsync(),
            substituteServiceProvider);

        callbackOneHandlerOne.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task InvokeAsync_ShouldResolveOnlyOnce_WhenNoMatchingHandler()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker());

        IServiceProvider? substituteServiceProvider = Substitute.For<IServiceProvider>();
        substituteServiceProvider
            .GetService(typeof(IEnumerable<IBrokerClientCallback>))
            .Returns(Array.Empty<IBrokerClientCallback>());

        IBrokerClientCallbacksInvoker invoker = serviceProvider.GetRequiredService<IBrokerClientCallbacksInvoker>();

        await invoker.InvokeAsync<ICallbackOneAsync>(
            handler => handler.HandleAsync(),
            substituteServiceProvider);
        await invoker.InvokeAsync<ICallbackTwoAsync>(
            handler => handler.HandleAsync(),
            substituteServiceProvider);
        await invoker.InvokeAsync<ICallbackOneAsync>(
            handler => handler.HandleAsync(),
            substituteServiceProvider);

        substituteServiceProvider.ReceivedWithAnyArgs(1).GetService(null!);
    }

    [Fact]
    public async Task InvokeAsync_ShouldLogAndRethrowHandlerExceptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddTransientBrokerClientCallback<ThrowingCallbackOneHandlerAsync>());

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
            .AddTransientBrokerClientCallback(_ => throw new InvalidOperationException("test")));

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
        IServiceProvider scopedServiceProvider = Substitute.For<IServiceProvider>();
        scopedServiceProvider
            .GetService(typeof(IEnumerable<IBrokerClientCallback>))
            .Returns(new[] { callbackOneHandlerOne });

        IServiceScope scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(scopedServiceProvider);

        IServiceScopeFactory serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().Returns(scope);

        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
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
        IServiceProvider scopedServiceProvider = Substitute.For<IServiceProvider>();
        scopedServiceProvider
            .GetService(typeof(IEnumerable<IBrokerClientCallback>))
            .Throws(new InvalidOperationException("test"));

        IServiceScope scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(scopedServiceProvider);

        IServiceScopeFactory serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().Returns(scope);

        IBrokerClientCallbacksInvoker invoker = new BrokerClientCallbacksInvoker(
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
                .AddSingletonBrokerClientCallback(callbackOneHandlerOne),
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
                .AddSingletonBrokerClientCallback(callbackOneHandlerOne),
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
            serviceScopeFactory,
            new FakeHostApplicationLifetime(),
            new SilverbackLoggerSubstitute<BrokerClientCallbacksInvoker>());

        Func<Task> act = () => invoker.InvokeAsync<ICallbackOneAsync>(callback => callback.HandleAsync()).AsTask();

        return act.ShouldNotThrowAsync();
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
