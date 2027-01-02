// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging;

internal abstract class CallbacksInvoker<TException>
    where TException : Exception
{
    private const string SeeInnerExceptionMessage = "See inner exception for details.";

    private readonly IServiceScopeFactory _serviceScopeFactory;

    private readonly ISilverbackLogger _logger;

    private readonly CancellationToken _applicationStoppingToken;

    protected CallbacksInvoker(
        IServiceScopeFactory serviceScopeFactory,
        IHostApplicationLifetime? applicationLifetime,
        ISilverbackLogger logger)
    {
        _logger = logger;
        _serviceScopeFactory = Check.NotNull(serviceScopeFactory);
        _applicationStoppingToken = applicationLifetime?.ApplicationStopping ?? CancellationToken.None;
    }

    public void Invoke<TCallback>(
        Action<TCallback> action,
        IServiceProvider? scopedServiceProvider = null,
        bool invokeDuringShutdown = true)
    {
        try
        {
            InvokeCore(action, scopedServiceProvider, invokeDuringShutdown);
        }
        catch (Exception ex)
        {
            _logger.LogCallbackError(ex);
            throw;
        }
    }

    public async ValueTask InvokeAsync<TCallback>(
        Func<TCallback, Task> action,
        IServiceProvider? scopedServiceProvider = null,
        bool invokeDuringShutdown = true)
    {
        try
        {
            await InvokeCoreAsync(action, scopedServiceProvider, invokeDuringShutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogCallbackError(ex);
            throw;
        }
    }

    protected abstract TException CreateInvocationException(string message, Exception innerException);

    protected abstract bool HasAny<TCallback>();

    protected abstract IEnumerable<TCallback> GetCallbacks<TCallback>(IServiceProvider scopedServiceProvider);

    private void TryInvoke<TCallback>(TCallback service, Action<TCallback> action)
    {
        try
        {
            action.Invoke(service);
        }
        catch (Exception ex)
        {
            throw CreateInvocationException(
                "An exception has been thrown by the callback. " +
                SeeInnerExceptionMessage,
                ex);
        }
    }

    private async Task TryInvokeAsync<TCallback>(TCallback service, Func<TCallback, Task> action)
    {
        try
        {
            await action.Invoke(service).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw CreateInvocationException(
                "An exception has been thrown by the callback. " +
                SeeInnerExceptionMessage,
                ex);
        }
    }

    private void InvokeCore<TCallback>(
        Action<TCallback> action,
        IServiceProvider? scopedServiceProvider,
        bool invokeDuringShutdown)
    {
        if (!HasAny<TCallback>() || _applicationStoppingToken.IsCancellationRequested && !invokeDuringShutdown)
            return;

        IServiceScope? scope = null;

        try
        {
            if (scopedServiceProvider == null)
            {
                scope = TryCreateServiceScope();

                if (scope == null)
                    return;

                scopedServiceProvider = scope.ServiceProvider;
            }

            foreach (TCallback service in GetCallbacks<TCallback>(scopedServiceProvider))
            {
                TryInvoke(service, action);
            }
        }
        catch (Exception ex) when (ex is not TException)
        {
            throw CreateInvocationException(
                $"Error occurred invoking the callbacks of type {typeof(TCallback).Name}. " +
                SeeInnerExceptionMessage,
                ex);
        }
        finally
        {
            DisposeScope<TCallback>(scope);
        }
    }

    // Not disposed asynchronously: the wait would block the thread raising the event (e.g. the one polling the client), and could deadlock
    private void DisposeScope<TCallback>(IServiceScope? scope)
    {
        try
        {
            scope?.Dispose();
        }
        catch (Exception ex)
        {
            throw CreateInvocationException(
                $"Error occurred disposing the services resolved for the callbacks of type {typeof(TCallback).Name}. " +
                $"These callbacks are invoked synchronously, so a service that implements {nameof(IAsyncDisposable)} must implement " +
                $"{nameof(IDisposable)} too. " +
                SeeInnerExceptionMessage,
                ex);
        }
    }

    private async ValueTask InvokeCoreAsync<TCallback>(
        Func<TCallback, Task> action,
        IServiceProvider? scopedServiceProvider,
        bool invokeDuringShutdown)
    {
        if (!HasAny<TCallback>() || _applicationStoppingToken.IsCancellationRequested && !invokeDuringShutdown)
            return;

        IServiceScope? scope = null;

        try
        {
            if (scopedServiceProvider == null)
            {
                scope = TryCreateServiceScope();

                if (scope == null)
                    return;

                scopedServiceProvider = scope.ServiceProvider;
            }

            foreach (TCallback service in GetCallbacks<TCallback>(scopedServiceProvider))
            {
                await TryInvokeAsync(service, action).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not TException)
        {
            throw CreateInvocationException(
                $"Error occurred invoking the callbacks of type {typeof(TCallback).Name}. " +
                SeeInnerExceptionMessage,
                ex);
        }
        finally
        {
            if (scope is IAsyncDisposable asyncDisposableScope)
                await asyncDisposableScope.DisposeAsync().ConfigureAwait(false);
            else
                scope?.Dispose();
        }
    }

    private IServiceScope? TryCreateServiceScope()
    {
        try
        {
            return _serviceScopeFactory.CreateScope();
        }
        catch (ObjectDisposedException)
        {
            // The application is probably being shutdown. Ignore the error to avoid polluting the logs.
            return null;
        }
    }
}
