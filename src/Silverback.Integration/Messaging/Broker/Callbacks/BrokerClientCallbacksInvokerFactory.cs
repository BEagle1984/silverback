// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

internal sealed class BrokerClientCallbacksInvokerFactory
{
    private readonly IServiceProvider _serviceProvider;

    private readonly IServiceScopeFactory _serviceScopeFactory;

    private readonly IHostApplicationLifetime _applicationLifetime;

    private readonly ISilverbackLogger<BrokerClientCallbacksInvoker> _logger;

    public BrokerClientCallbacksInvokerFactory(
        IServiceProvider serviceProvider,
        IServiceScopeFactory serviceScopeFactory,
        IHostApplicationLifetime applicationLifetime,
        ISilverbackLogger<BrokerClientCallbacksInvoker> logger)
    {
        _serviceProvider = Check.NotNull(serviceProvider);
        _serviceScopeFactory = Check.NotNull(serviceScopeFactory);
        _applicationLifetime = Check.NotNull(applicationLifetime);
        _logger = Check.NotNull(logger);
    }

    /// <summary>
    ///     Creates the invoker of the callbacks registered globally or for a broker, followed by the ones of a client.
    /// </summary>
    /// <typeparam name="TCallbackBase">
    ///     The marker interface of the global or broker-wide callbacks.
    /// </typeparam>
    /// <param name="clientCallbacks">
    ///     The callbacks of the client, if the invoker is created for one.
    /// </param>
    /// <returns>
    ///     The <see cref="IBrokerClientCallbacksInvoker" />.
    /// </returns>
    public IBrokerClientCallbacksInvoker Create<TCallbackBase>(params IEnumerable<BrokerCallbackRegistration> clientCallbacks)
        where TCallbackBase : class =>
        new BrokerClientCallbacksInvoker(
            [.. _serviceProvider.GetRequiredService<BrokerCallbackCollection<TCallbackBase>>().GetRegistrations(), .. clientCallbacks],
            _serviceScopeFactory,
            _applicationLifetime,
            _logger);
}
