// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

internal sealed class BrokerClientCallbacksInvoker : CallbacksInvoker<BrokerClientCallbackInvocationException>, IBrokerClientCallbacksInvoker
{
    private readonly BrokerCallbackRegistration[] _registrations;

    public BrokerClientCallbacksInvoker(
        IEnumerable<BrokerCallbackRegistration> registrations,
        IServiceScopeFactory serviceScopeFactory,
        IHostApplicationLifetime applicationLifetime,
        ISilverbackLogger<BrokerClientCallbacksInvoker> logger)
        : base(serviceScopeFactory, applicationLifetime, logger)
    {
        _registrations = [.. Check.NotNull(registrations)];
    }

    protected override BrokerClientCallbackInvocationException CreateInvocationException(string message, Exception innerException) =>
        new(message, innerException);

    protected override bool HasAny<TCallback>() => Array.Exists(_registrations, registration => registration.CanHandle<TCallback>());

    // All created before the first one is invoked: if one can't be created, the others would be invoked again when the event is retried
    protected override IEnumerable<TCallback> GetCallbacks<TCallback>(IServiceProvider scopedServiceProvider) =>
    [
        .. _registrations
            .Where(registration => registration.CanHandle<TCallback>())
            .Select(registration => registration.GetHandler(scopedServiceProvider))
            .OfType<TCallback>()
    ];
}
