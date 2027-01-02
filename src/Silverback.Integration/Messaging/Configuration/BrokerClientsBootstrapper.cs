// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Consuming;
using Silverback.Util;

namespace Silverback.Messaging.Configuration;

internal sealed class BrokerClientsBootstrapper
{
    private readonly IServiceScopeFactory _scopeFactory;

    private readonly IBrokerClientCallbacksInvoker _callbackInvoker;

    private readonly IBrokerClientCollection _clients;

    private readonly CancellationToken _applicationStoppingToken;

    private readonly ISilverbackLogger<BrokerClientsConfigurationBuilder> _logger;

    public BrokerClientsBootstrapper(
        IServiceScopeFactory scopeFactory,
        IBrokerClientCallbacksInvoker callbackInvoker,
        IBrokerClientCollection clients,
        IHostApplicationLifetime applicationLifetime,
        ISilverbackLogger<BrokerClientsConfigurationBuilder> logger)
    {
        _scopeFactory = Check.NotNull(scopeFactory);
        _callbackInvoker = Check.NotNull(callbackInvoker);
        _clients = Check.NotNull(clients);
        _applicationStoppingToken = Check.NotNull(applicationLifetime).ApplicationStopping;
        _logger = Check.NotNull(logger);
    }

    public async ValueTask InitializeAllAsync()
    {
        using IServiceScope scope = _scopeFactory.CreateScope();

        InvokeConfigurators(scope);
        InvokeClientsInitializers(scope);
        await InvokeClientsConfiguredCallbacksAsync().ConfigureAwait(false);
    }

    // The callbacks that haven't begun yet are skipped when the token is canceled or the application is stopping
    public async ValueTask InvokeClientsConnectedCallbacksAsync(CancellationToken cancellationToken)
    {
        BrokerClientsConnectedCallbackContext context = new(_clients, _applicationStoppingToken);

        await _callbackInvoker.InvokeAsync<IBrokerClientsConnectedCallback>(InvokeAsync).ConfigureAwait(false);

        // Caught here because the callbacks invoker would log the cancellation as an error
        async Task InvokeAsync(IBrokerClientsConnectedCallback callback)
        {
            if (cancellationToken.IsCancellationRequested || _applicationStoppingToken.IsCancellationRequested)
                return;

            try
            {
                await callback.OnBrokerClientsConnectedAsync(context).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCanceledByApplicationStopping(ex))
            {
                _logger.LogClientsConnectedCallbackCanceled(ex);
            }
        }
    }

    private static bool IsTimeout(Exception exception) =>
        exception.InnerException is TimeoutException ||
        exception is AggregateException aggregateException && aggregateException.Flatten().InnerExceptions.Any(IsTimeout);

    private static void InvokeClientsInitializers(IServiceScope scope)
    {
        foreach (IBrokerClientsInitializer initializer in scope.ServiceProvider.GetServices<IBrokerClientsInitializer>())
        {
            initializer.Initialize();
        }
    }

    private void InvokeConfigurators(IServiceScope scope)
    {
        BrokerClientsConfigurationBuilder brokerClientsConfigurationBuilder = new(scope.ServiceProvider);

        foreach (IBrokerClientsConfigurator configurator in scope.ServiceProvider.GetServices<IBrokerClientsConfigurator>())
        {
            InvokeConfigurator(configurator, brokerClientsConfigurationBuilder);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private void InvokeConfigurator(
        IBrokerClientsConfigurator configurator,
        BrokerClientsConfigurationBuilder brokerClientsConfigurationBuilder)
    {
        try
        {
            configurator.Configure(brokerClientsConfigurationBuilder);
        }
        catch (Exception ex)
        {
            _logger.LogEndpointConfiguratorError(configurator, ex);
        }
    }

    // The token of the exception doesn't tell who canceled it, since the callback can link the token of the context to its own. A timeout
    // can be recognized only if it's reported as such, like the one of the HttpClient.
    private bool IsCanceledByApplicationStopping(Exception exception) =>
        _applicationStoppingToken.IsCancellationRequested &&
        StopCancellationHelper.IsCancellation(exception) &&
        !IsTimeout(exception);

    private async ValueTask InvokeClientsConfiguredCallbacksAsync()
    {
        BrokerClientsConfiguredCallbackContext context = new(_clients);

        await _callbackInvoker.InvokeAsync<IBrokerClientsConfiguredCallback>(callback => callback.OnBrokerClientsConfiguredAsync(context))
            .ConfigureAwait(false);
    }
}
